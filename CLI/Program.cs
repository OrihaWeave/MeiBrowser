using System.Diagnostics;
using System.Text.RegularExpressions;
using Core;
using Newtonsoft.Json.Linq;

namespace CLI;

internal static class Program
{
    // Core logs through Console.WriteLine; keep the real stdout for our own output and
    // route Core's chatter to stderr only when --verbose is given
    private static TextWriter Out = Console.Out;

    private const string Usage = """
        meibrowser-cli - command line front end for MeiBrowser Core

        Usage:
          meibrowser-cli versions  -g <game> -r <region> [--legacy]
          meibrowser-cli packages  -g <game> -r <region> -v <version> [--pre]
          meibrowser-cli list      -g <game> -r <region> -v <version> [selection] [--summary <depth>] [--save <file>]
          meibrowser-cli download  -g <game> -r <region> -v <version> [selection] -o <dir> [download options]

        Games:   hk4e (Genshin), hkrpg (Star Rail), nap (ZZZ), bh3 (Honkai 3rd), hyg
        Regions: CN, OS

        Selection:
          -c, --category <id|field>  Sophon manifest: category_id or matching_field (default: game)
          -m, --mode <mode>          sophon (default) | files | zip | update   (files/zip/update use legacy dispatch data)
              --pre                  use the pre-download branch
              --diff-from <version>  keep only files new or changed since <version> (sophon only)
              --custom-url <url>     use a raw getBuild url instead of game/region/version
              --build-file <file>    use a saved getBuildWithStokenLogin json (betas / devkits)
          -i, --include <regex>      keep only files whose path matches (repeatable)
          -x, --exclude <regex>      drop files whose path matches (repeatable)
              --minimal              launchable client without game resources (see README of CLI)

        Download options:
          -o, --out <dir>            destination folder
          -j, --jobs <n>             parallel files (default 8)
              --retries <n>          attempts per file and per chunk (default 4)
              --timeout <sec>        per request timeout (default 60)
              --no-verify            trust size of files already on disk instead of re-hashing
              --dry-run              print what would be downloaded and exit

        Common:
              --verbose              show Core's internal log on stderr
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Out = Console.Out;

        Options opt;
        try
        {
            opt = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            Console.Error.WriteLine("run with --help for usage");
            return 2;
        }

        if (opt.Command is null or "help" || opt.Has("help"))
        {
            Out.WriteLine(Usage);
            return 0;
        }

        Console.SetOut(opt.Has("verbose") ? Console.Error : TextWriter.Null);

        try
        {
            return opt.Command switch
            {
                "versions" => await CmdVersions(opt),
                "packages" => await CmdPackages(opt),
                "list" => await CmdList(opt),
                "download" => await CmdDownload(opt),
                _ => throw new ArgumentException($"unknown command '{opt.Command}'")
            };
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.GetType().Name}: {ex.Message}");
            if (opt.Has("verbose")) Console.Error.WriteLine(ex);
            return 1;
        }
    }

    #region commands

    private static async Task<int> CmdVersions(Options opt)
    {
        var (game, region) = (opt.Game, opt.Region);
        if (opt.Has("legacy"))
        {
            foreach (var v in await Dispatch.GetDispatchVersions(game))
                Out.WriteLine(v);
            return 0;
        }

        var (versions, packageId, _, _) = await Meta.GetVersions(game, region);
        foreach (var v in versions) Out.WriteLine(v);
        Console.Error.WriteLine($"package_id: {packageId}");
        return 0;
    }

    private static async Task<int> CmdPackages(Options opt)
    {
        var packages = await GetSophonPackages(opt);
        Out.WriteLine($"{"category_id",-12} {"matching_field",-16} category_name");
        foreach (var p in packages)
            Out.WriteLine($"{p[0],-12} {p[1],-16} {p[2]}");
        return 0;
    }

    private static async Task<int> CmdList(Options opt)
    {
        var (assets, _) = await LoadAssets(opt);
        var files = assets.Where(a => a.AssetType != 64).ToList();

        if (opt.Get("summary") is { } depthText)
        {
            int depth = int.Parse(depthText);
            var groups = files
                .GroupBy(a => string.Join('/', a.AssetName.Replace('\\', '/').Split('/').Take(depth)))
                .Select(g => (Path: g.Key, Count: g.Count(), Size: g.Sum(a => a.AssetSize)))
                .OrderByDescending(g => g.Size);
            foreach (var g in groups)
                Out.WriteLine($"{Utils.FormatSize(g.Size),12} {g.Count,7}  {g.Path}");
        }
        else
        {
            foreach (var a in files.OrderBy(a => a.AssetName, StringComparer.OrdinalIgnoreCase))
                Out.WriteLine($"{Utils.FormatSize(a.AssetSize),12}  {a.AssetHashMd5,-32}  {a.AssetName}");
        }

        if (opt.Get("save") is { } savePath)
            await File.WriteAllLinesAsync(savePath, files.Select(a => $"{a.AssetName}\t{a.AssetSize}\t{a.AssetHashMd5}"));

        Out.WriteLine($"-- {files.Count} file(s), {Utils.FormatSize(files.Sum(a => a.AssetSize))}");
        return 0;
    }

    private static async Task<int> CmdDownload(Options opt)
    {
        var outDir = opt.Get("out") ?? throw new ArgumentException("--out is required for download");
        var (assets, downloadUrl) = await LoadAssets(opt);
        var files = assets.Where(a => a.AssetType != 64).ToList();

        Out.WriteLine($"{files.Count} file(s), {Utils.FormatSize(files.Sum(a => a.AssetSize))} -> {Path.GetFullPath(outDir)}");
        if (opt.Has("dry-run"))
        {
            foreach (var a in files.OrderBy(a => a.AssetName, StringComparer.OrdinalIgnoreCase))
                Out.WriteLine($"{Utils.FormatSize(a.AssetSize),12}  {a.AssetName}");
            return 0;
        }

        int retries = int.Parse(opt.Get("retries") ?? "4");
        var options = new DownloadOptions
        {
            MaxParallelFiles = int.Parse(opt.Get("jobs") ?? "8"),
            MaxAttemptsPerFile = retries,
            MaxAttemptsPerChunk = retries,
            RequestTimeout = TimeSpan.FromSeconds(int.Parse(opt.Get("timeout") ?? "60")),
            VerifyExistingFiles = !opt.Has("no-verify"),
        };

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            if (cts.IsCancellationRequested) return; // second Ctrl+C kills the process
            e.Cancel = true;
            Console.Error.WriteLine("\ncancelling... (press Ctrl+C again to force)");
            cts.Cancel();
        };

        var progress = new ConsoleProgress();
        var sw = Stopwatch.StartNew();
        var result = await new Download().DownloadFilesAsync(files, downloadUrl, progress, outDir, cts.Token, options);
        progress.Finish();

        Out.WriteLine($"finished in {sw.Elapsed:hh\\:mm\\:ss}: {result.Succeeded} ok ({result.Skipped} already present), {result.Failures.Count} failed{(result.Cancelled ? ", cancelled" : "")}");
        foreach (var f in result.Failures)
            Console.Error.WriteLine($"  FAILED {f.AssetName}: {f.Reason}");

        return result.AllSucceeded ? 0 : 1;
    }

    #endregion

    #region asset loading

    private static async Task<List<string[]>> GetSophonPackages(Options opt)
    {
        if (opt.Get("custom-url") is { } url)
            return await Meta.GetCustomPackages(url);

        var (game, region) = (opt.Game, opt.Region);
        var (_, packageId, password, prePassword) = await Meta.GetVersions(game, region);
        var version = opt.Version;
        if (opt.Has("pre"))
            return await Meta.GetPackages(region, $"{version} (pre-download)", packageId, prePassword);
        return await Meta.GetPackages(region, version, packageId, password);
    }

    private static async Task<(List<SophonManifestAssetProperty>, string)> LoadAssets(Options opt)
    {
        string mode = (opt.Get("mode") ?? "sophon").ToLowerInvariant();
        SophonManifestProto manifest;
        string downloadUrl;

        if (mode == "sophon")
        {
            if (opt.Get("build-file") is { } buildFile)
            {
                (manifest, downloadUrl) = await Sophon.GetManifest("custom", "", "", "", await File.ReadAllTextAsync(buildFile));
            }
            else
            {
                string categoryId = await ResolveCategory(opt);
                if (opt.Get("custom-url") is { } url)
                    (manifest, downloadUrl) = await Sophon.GetManifest("custom", "", url, categoryId);
                else
                    (manifest, downloadUrl) = await Sophon.GetManifest(opt.Game, SophonVersion(opt), opt.Region, categoryId);

                if (opt.Get("diff-from") is { } prev)
                {
                    var (prevManifest, _) = await Sophon.GetManifest(opt.Game, $"{prev}.0", opt.Region, categoryId);
                    var prevMap = prevManifest.Assets.ToDictionary(a => a.AssetName, a => a.AssetHashMd5);
                    var changed = manifest.Assets.Where(a => !prevMap.TryGetValue(a.AssetName, out var h) || h != a.AssetHashMd5).ToList();
                    manifest = new SophonManifestProto();
                    manifest.Assets.AddRange(changed);
                }
            }
        }
        else if (mode is "files" or "zip" or "update")
        {
            (manifest, downloadUrl) = await Dispatch.GetFiles(opt.Game, opt.Version, mode);
        }
        else
        {
            throw new ArgumentException($"unknown mode '{mode}'");
        }

        var assets = manifest.Assets.ToList();
        return (ApplyFilters(assets, opt), downloadUrl);
    }

    private static string SophonVersion(Options opt) =>
        opt.Has("pre") ? $"{opt.Version} (pre-download).0" : $"{opt.Version}.0";

    private static async Task<string> ResolveCategory(Options opt)
    {
        string wanted = opt.Get("category") ?? "game";
        var packages = await GetSophonPackages(opt);
        var hit = packages.FirstOrDefault(p => p[0] == wanted)
                  ?? packages.FirstOrDefault(p => string.Equals(p[1], wanted, StringComparison.OrdinalIgnoreCase));
        if (hit == null)
            throw new ArgumentException(
                $"category '{wanted}' not found; available: {string.Join(", ", packages.Select(p => $"{p[0]}/{p[1]}"))}");
        Console.Error.WriteLine($"category: {hit[0]} ({hit[1]}, {hit[2]})");
        return hit[0];
    }

    private static List<SophonManifestAssetProperty> ApplyFilters(List<SophonManifestAssetProperty> assets, Options opt)
    {
        var includes = opt.GetAll("include").Select(MakeRegex).ToList();
        var excludes = opt.GetAll("exclude").Select(MakeRegex).ToList();

        if (opt.Has("minimal"))
        {
            var preset = MinimalPreset.For(opt.Game)
                         ?? throw new ArgumentException($"--minimal has no preset for game '{opt.Game}'");
            excludes.AddRange(preset.Select(MakeRegex));
        }

        if (includes.Count == 0 && excludes.Count == 0)
            return assets;

        return assets
            .Where(a => a.AssetType != 64) // directory entries are recreated on demand
            .Where(a =>
            {
                string name = a.AssetName.Replace('\\', '/');
                if (includes.Count > 0 && !includes.Any(r => r.IsMatch(name))) return false;
                return !excludes.Any(r => r.IsMatch(name));
            })
            .ToList();
    }

    private static Regex MakeRegex(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    #endregion
}

/// Paths excluded by --minimal: everything the client streams in as game content, keeping
/// the executable, engine data, plugins and the small bootstrap files the launcher checks
internal static class MinimalPreset
{
    public static string[]? For(string game) => game switch
    {
        // Keeps exe, engine data, Managed/Native/Plugins, SDK resources, revision and
        // version index files and Minimum.pck; drops the ~130 GB of streamed content
        "hk4e" =>
        [
            @"_Data/StreamingAssets/AssetBundles/blocks/",
            @"_Data/StreamingAssets/AudioAssets/(?!Minimum\.pck$).*\.pck$",
            @"_Data/StreamingAssets/VideoAssets/.*\.usm$",
        ],
        _ => null
    };
}

internal sealed class ConsoleProgress : IProgress<DownloadProgress>
{
    private readonly object sync = new();
    private long lastMs = -1000;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly bool interactive = !Console.IsErrorRedirected;
    private int lastLen;

    public void Report(DownloadProgress p)
    {
        lock (sync)
        {
            long now = clock.ElapsedMilliseconds;
            int interval = interactive ? 250 : 5000;
            if (now - lastMs < interval) return;
            lastMs = now;

            string eta = p.Eta is { } e ? e.ToString(@"hh\:mm\:ss") : "--:--:--";
            string line =
                $"{p.Fraction * 100,6:0.0}%  {Utils.FormatSize(p.BytesCompleted)}/{Utils.FormatSize(p.TotalBytes)}  " +
                $"{Utils.FormatSize((long)p.Network.BytesPerSecond)}/s  files {p.FilesCompleted}/{p.TotalFiles}" +
                (p.FilesFailed > 0 ? $" ({p.FilesFailed} failed)" : "") + $"  eta {eta}";

            if (interactive)
            {
                Console.Error.Write("\r" + line.PadRight(lastLen));
                lastLen = line.Length;
            }
            else
            {
                Console.Error.WriteLine(line);
            }
        }
    }

    public void Finish()
    {
        lock (sync)
        {
            if (interactive && lastLen > 0) Console.Error.WriteLine();
        }
    }
}

internal sealed class Options
{
    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["g"] = "game", ["r"] = "region", ["v"] = "version", ["c"] = "category", ["m"] = "mode",
        ["i"] = "include", ["x"] = "exclude", ["o"] = "out", ["j"] = "jobs", ["h"] = "help",
    };

    private static readonly HashSet<string> Flags =
        ["pre", "legacy", "minimal", "no-verify", "dry-run", "verbose", "help"];

    private readonly Dictionary<string, List<string>> values = new();

    public string? Command { get; private set; }

    public string Game => Get("game") ?? throw new ArgumentException("--game is required");
    public string Region => (Get("region") ?? "OS").ToUpperInvariant();
    public string Version => Get("version") ?? throw new ArgumentException("--version is required");

    public bool Has(string key) => values.ContainsKey(key);
    public string? Get(string key) => values.TryGetValue(key, out var v) ? v[^1] : null;
    public IEnumerable<string> GetAll(string key) => values.TryGetValue(key, out var v) ? v : [];

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith('-'))
            {
                if (o.Command != null) throw new ArgumentException($"unexpected argument '{a}'");
                o.Command = a.ToLowerInvariant();
                continue;
            }

            string key = a.TrimStart('-');
            string? inline = null;
            int eq = key.IndexOf('=');
            if (eq >= 0) { inline = key[(eq + 1)..]; key = key[..eq]; }
            if (Aliases.TryGetValue(key, out var full)) key = full;

            string value;
            if (Flags.Contains(key)) value = "true";
            else if (inline != null) value = inline;
            else if (i + 1 < args.Length) value = args[++i];
            else throw new ArgumentException($"--{key} needs a value");

            if (!o.values.TryGetValue(key, out var list)) o.values[key] = list = [];
            list.Add(value);
        }
        return o;
    }
}

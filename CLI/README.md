# meibrowser-cli

Command line front end for MeiBrowser's `Core` library: same Sophon / legacy sources,
same resumable chunked downloader with MD5 verification, no GUI.

## Build

```
dotnet build CLI/CLI.csproj -c Release
# or a single self-contained exe
dotnet publish CLI/CLI.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Examples

```
meibrowser-cli versions -g hk4e -r CN
meibrowser-cli packages -g hk4e -r CN -v 7.3
meibrowser-cli list     -g hk4e -r CN -v 7.3 --summary 3
meibrowser-cli list     -g hk4e -r CN -v 7.3 -c zh-cn            # a voice pack
meibrowser-cli download -g hk4e -r CN -v 7.3 --minimal -o D:\YuanShen
meibrowser-cli download -g hk4e -r OS -v 7.3 -i "\.dll$" -o out   # only dlls
meibrowser-cli download -g hk4e -r CN -v 7.3 --diff-from 7.2 -o diff
```

Downloads resume: files already on disk are re-hashed and skipped, partially written
Sophon files keep every chunk whose MD5 already matches. Ctrl+C stops cleanly.

## `--minimal` (hk4e)

Drops the streamed game content and keeps everything needed for the client to start:

| excluded                                    | why                     |
|---------------------------------------------|-------------------------|
| `StreamingAssets/AssetBundles/blocks/**`    | ~59 GB of asset blocks  |
| `StreamingAssets/AudioAssets/*.pck` except `Minimum.pck` | ~26 GB of audio |
| `StreamingAssets/VideoAssets/**/*.usm`      | ~47 GB of cutscenes     |

Version / revision index files (`*_revision`, `video_versions_streaming`) are kept so the
install still identifies as the right build. For 7.3 CN this is 354 files, about 1.14 GB
out of 133 GB. The client starts, but the game cannot be played without the resources.

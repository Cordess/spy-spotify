# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

Spytify: a Windows-only WinForms app (.NET Framework 4.6.1) that records Spotify Desktop's audio output via WASAPI loopback, splits it into one file per track (WAV or MP3), mutes/skips ads, and writes ID3 tags + album art from Last.fm or the Spotify Web API. It does not download anything; it records in real time.

## Build & test

All projects are SDK-style `.csproj` targeting `net461` (packages via `PackageReference`; `Microsoft.NETFramework.ReferenceAssemblies` makes `dotnet build` work without a targeting pack). Both `dotnet` and Visual Studio's `MSBuild.exe` work.

```sh
dotnet build EspionSpotify.sln                    # Spytify + Updater + FakeSpotify
dotnet build EspionSpotify.Tests/EspionSpotify.Tests.csproj
dotnet test  EspionSpotify.Tests/EspionSpotify.Tests.csproj
dotnet test  EspionSpotify.Tests/EspionSpotify.Tests.csproj --filter "FullyQualifiedName~TranslationTests"   # one class
dotnet test  EspionSpotify.Tests/EspionSpotify.Tests.csproj --filter "FullyQualifiedName=EspionSpotify.Tests.TrackTests.<Method>"
```

- `EspionSpotify.Tests` (xUnit + Moq + `System.IO.Abstractions.TestingHelpers`) is **not in the .sln**; build/test it by project path.
- `MapperID3Tests.APITrack_ReturnsPartTags` downloads album art from the network and currently fails; it is a known pre-existing failure.
- VS Code: `.vscode/tasks.json` (build/test) and `launch.json` (`clr` debugger for Spytify.exe / FakeSpotify's Spotify.exe). The `clr` debugger needs portable PDBs, which is why Debug uses the SDK default `DebugType`.
- No linter/CI config in the repo (`appveyor.yml` is empty).

## Project build quirks (don't "clean up" without checking)

- `GenerateAssemblyInfo=false`: versions live in each `Properties/AssemblyInfo.cs` (Spytify's version is compared against GitHub releases for update prompts).
- `AppendTargetFrameworkToOutputPath=false`: output stays in `bin\<Config>\`. The Updater builds **into** `EspionSpotify\bin\<Config>\Updater\` because it ships inside Spytify's folder.
- `GenerateResourceUsePreserializedResources` + `System.Resources.Extensions` are required for `dotnet build` to embed the bitmaps/icons in WinForms `.resx` files.
- `Controls/MetroCredentialsForm.resx` has an explicit `DependentUpon` so its manifest name stays `EspionSpotify.Controls.FrmSpotifyAPICredentials` (the class name, not the file name); `ComponentResourceManager` relies on it.
- `Drivers/` (VB-Audio Virtual Cable `.inf/.sys/.cat`) is copied to output; the cable installer `.exe`s were removed and exist only as `*.noexe` placeholders. `NAudio.Lame`'s package targets copy `libmp3lame.32/64.dll` to output.

## Architecture

Projects:
- **EspionSpotify** → `Spytify.exe`, the app.
- **EspionSpotify.Updater** → `Updater.exe`, console app that downloads/extracts a GitHub release. On next start, `EspionSpotify/Updater.cs` moves `tmp_updater\Updater` into place and runs `Settings.Default.Upgrade()`.
- **EspionSpotify.FakeSpotify** → builds an exe literally named `Spotify.exe` that plays a tone and sets its window title, so the recorder can be exercised without real Spotify.

### How a recording session flows

1. **`frmEspionSpotify`** (MetroFramework UI, implements `IFrmEspionSpotify`) owns a `UserSettings` instance built from `Properties.Settings.Default` (persisted user settings, see `App.config`), picks the metadata provider by assigning the global `ExternalAPI.Instance` (`LastFMAPI`, `SpotifyAPI`, or `NoneAPI`), and starts a `Watcher`.
2. **`Watcher`** is the session loop: finds the Spotify audio session, polls every 500 ms for stop conditions, and reacts to `SpotifyHandler` events. On each track change it stops the previous `Recorder` and starts a new one as a `RecorderTask`; it also mutes ads via the audio session.
3. **Track detection has no Spotify API dependency**: `SpotifyProcess` reads the main Spotify process's **window title**, and `SpotifyStatus` parses it (`"Artist - Title"`, `" - "` / `" ("` separators) into a `Track`. A title without an artist separator while audio plays is treated as an ad. `SpotifyHandler` polls this on a 70 ms timer and raises `OnTrackChange` / `OnPlayStateChange` / `OnTrackTimeChange`. `SpotifyStatus.GetTrack()` then enriches the track through `ExternalAPI.Instance`.
4. **Audio pipeline**: `MainAudioSession` / `AudioMMDevicesManager` select the render endpoint and locate Spotify's session; `AudioThrottler` runs a `WasapiLoopbackCapture` into a ~4 s `AudioCircularBuffer` and trims silence at track boundaries; `Recorder` reads from the throttler into a temp WAV, then writes/encodes to the final file (MP3 via NAudio.Lame, downmixing/resampling when the format exceeds MP3 limits) and applies tags via `MapperID3` (TagLibSharp). `FileManager` builds output paths/names from `UserSettings`.
5. **`Router/AudioRouter`** uses undocumented Windows `IAudioPolicyConfigFactory` COM interfaces (separate impls for 21H2+ vs downlevel) to move Spotify's process to a chosen audio endpoint.

### Translations

- UI/log strings live in `Translations/en.resx` and `fr.resx`, with keys mirrored in the `Enums/TranslationKeys` enum and exposed via `Translations/I18nKeys` (`I18NKeys.*`).
- Adding a string means updating **all four** (both resx, the enum, `I18nKeys`). `TranslationTests` asserts every resx key matches an enum member and that counts are equal.
- New languages are registered in `Translations/Languages.cs`.

### Testability conventions

- Classes take seams via a **public** constructor overload: `IFileSystem` (System.IO.Abstractions), `IProcessManager`, `ISpotifyProcess`, `IMainAudioSession`, `IFrmEspionSpotify`. A convenience (often `internal`) constructor wires the real implementations.
- There is no `InternalsVisibleTo`, so tests can only use public members.

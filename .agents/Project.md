# General
- NEVER modify core `.md` in `.agents` folder unless user explicitly asks
- User instructions always override `.agents`
- Use vanilla/library methods in priority if found
- NEVER make edits to game/library sources

# Build
- Build command: `dotnet build` with `--no-restore` (avoid NuGet)
- NEVER add your own postbuild arguments to build command
- Never modify output directory (ex. `BepInEx`) contents - overwritten on build
- Build project `.csproj` not `.sln`

# Game
- Subnautica source: `%userprofile%\Documents\GitHub\Subnautica\SN_Source\Subnautica_Assembly\Assembly-CSharp`
- Subnautica game: `C:\Program Files (x86)\Steam\steamapps\common\Subnautica`
- BZ Source: `%userprofile%\Documents\GitHub\Subnautica\SN_Source\SubnauticaBZ_Assembly\Assembly-CSharp`
- BZ game: `C:\Program Files (x86)\Steam\steamapps\common\SubnauticaZero`

# Libraries
- Nautilus source: `%userprofile%\Documents\GitHub\Subnautica\Nautilus*`

# Localization
- Nautilus has no lookup API
- Mod `Translation.cs` caches, wraps calls to vanilla/Nautilus
- Missing key non-English fallback to `English.json`
- User-facing strings: `Shared\Localization\*.json` (filenames match `C:\Program Files (x86)\Steam\steamapps\common\Subnautica\Subnautica_Data\StreamingAssets\SNUnmanagedData\LanguageFiles`)
- `LanguageHandler.RegisterLocalizationFolder()` in `ModPlugin.Awake()`

# Shared files
- `Shared` subfolder files single source of truth if included in project
- Included as `<Link>` in `csproj`

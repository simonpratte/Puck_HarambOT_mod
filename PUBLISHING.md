# Publishing HarambOT to the Puck Steam Workshop (SteamCMD)

Puck app id: **2994020**. SteamCMD installed at `D:\SteamCMD`.

## Layout (`publish/`)

```
publish/
  content/                 <- everything the mod needs at runtime
    GorillaMod.dll         (Release build — the assembly is still named GorillaMod internally;
                            the Workshop title "HarambOT" is set in upload.vdf and is independent)
    gorilla_mask.png       (the printed gorilla-face mask; loaded from next to the DLL)
  preview.png              <- Steam Workshop preview (1024x1024, < 1 MB)
  upload.vdf               <- metadata; SteamCMD writes the new item id back into it on first upload
```

The gunshot is synthesized in code, so — unlike Final10Countdown — there are no audio or font
assets to ship. Only the DLL and the mask image.

## Re-stage before each upload (after code/asset changes)

```powershell
dotnet build .\GorillaMod.csproj -c Release
Copy-Item bin\Release\net4.8\GorillaMod.dll publish\content -Force
Copy-Item gorilla_mask.png            publish\content -Force
# Re-generate preview.png only if the image changed (square, 1024x1024, keep it under 1 MB).
```

## Upload

```
D:\SteamCMD\steamcmd.exe
login YOUR_STEAM_USERNAME
workshop_build_item "C:\Users\thewh\Documents\Projet PERSO\puck-modding\GorillaMod\publish\upload.vdf"
quit
```

(You will be prompted for your password and Steam Guard code. You must own Puck on this account.)

## Notes

- **First upload**: `publishedfileid` is empty in `upload.vdf`. On success, SteamCMD writes the new
  Workshop item id back into the file. Do not clear it afterwards.
- **Updates**: edit `changenote`, re-stage, and run the same `workshop_build_item` command. The
  populated `publishedfileid` makes it update the existing item instead of creating a new one.
- **Visibility**: `0` public, `1` friends-only, `2` hidden/private, `3` unlisted. Currently `0`.
  Do NOT publish as Hidden (`2`): Puck hangs on load because it cannot fetch a hidden item's
  preview. Use Public (`0`) or Unlisted (`3`) — set `3` first if you want to eyeball the live item
  before announcing it.
- **Never run the local plugin and a subscription at the same time.** Puck loads subscribed Workshop
  mods in addition to `Plugins/`, so having both `Plugins/GorillaMod` AND a subscription to this item
  loads the mod twice and hard-freezes the game on load. While developing, keep the local
  `Plugins/GorillaMod` copy and stay unsubscribed. To test the *published* build, delete or rename
  `Plugins/GorillaMod` first, then subscribe.

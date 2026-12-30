# WideFOV
gtag mod / slider for increasing in-game FOV, comes with lots of configuration and separation for horizontal/vertical axis as well as easing.

## Building the project

requirements:
- a recent .NET SDK
- Gorilla Tag (PCVR) with BepInEx installed, since the build NEEDS those DLLs from your game folder

clone *into* your Gorilla Tag folder, so it appears as `Gorilla Tag/WideFOV/`, then from `WideFOV/`:

```sh
dotnet build src/WideFOV.csproj -c Release
```

cloned somewhere else? point it to your game instead:

```sh
dotnet build src/WideFOV.csproj -c Release -p:GameDir="$HOME/.local/share/Steam/steamapps/common/Gorilla Tag"
```
*or wherever else you have your game installed to*

on windows, just use your own path, usually `C:\Program Files (x86)\Steam\steamapps\common\Gorilla Tag`

## Installation

### install from release

extract WideFOV.zip, and put `WideFOV.dll` into `Gorilla Tag/BepInEx/Plugins`, launch the game and you should see the menu on your PC's screen.

### manual install

after building, copy `src/bin/Release/netstandard2.1/WideFOV.dll` into `Gorilla Tag/BepInEx/plugins/`

linux/proton: set the steam launch options to `WINEDLLOVERRIDES="winhttp=n,b" %command%` or BepInEx won't load

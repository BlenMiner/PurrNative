# PurrNative

C/C++ in Unity with hot reload. No per-platform builds, no setup.

## Install

Package Manager > **+** > **Install package from git URL**:

```
https://github.com/BlenMiner/PurrNative.git?path=Assets/PurrNative
```

## Use it

1. Right-click in the Project window: **Create > PurrNative > Native Library (C++)**, name it (say `Fluid`).
2. First time only: click **Download** when it asks for Zig (~50 MB, once per machine).
3. Call it from C#: `Fluid.Add(2, 3)`.
4. Edit `fluid.cpp` and save. It's live about a second later, in play mode too.

To add a function, declare it in `fluid.h` with `PN_API` and implement it in the `.cpp`. The C#
method appears on its own: `fluid_step` becomes `Fluid.Step`.

If the name is already a type somewhere (`Physics`, `Math`, ...) the class gets a `Native` suffix
(`PhysicsNative`), so it never shadows `UnityEngine.Physics` in your scripts. Creating it inside a
folder with an `.asmdef` adds the reference to that `.asmdef` for you.

```c
#pragma once
#include "purrnative.h"

PN_STRUCT typedef struct fluid_particle { float pos[3]; float vel[3]; int32_t id; } fluid_particle;

PN_API void fluid_step(fluid_particle* particles, int32_t count, float dt);  // Fluid.Step(Particle*, int, float)
```

## Building players

Nothing to do:

- **IL2CPP** (any platform): Unity compiles your `.c`/`.cpp` files into the game.
- **Mono** (Windows, Linux, macOS): the binaries are cross-compiled before the build if anything changed.
  Commit the library's `Plugins` folder so people without Zig can build too.

## What can cross into C#

| C | C# |
|---|---|
| `int8_t` ... `uint64_t`, `int`, `float`, `double` | `sbyte` ... `ulong`, `int`, `float`, `double` |
| `bool` | `bool` |
| `size_t`, `intptr_t` | `nuint`, `nint` |
| `PN_STRUCT` structs (fields of the above, fixed arrays) | a struct with the same layout |
| pointers to any of those | pointers |

`long` is rejected (it is 32-bit on Windows, 64-bit elsewhere). Anything unsupported is an error that
points at the header line.

## Rules

- **Native globals reset on every save.** Keep state in memory you pass in from C#.
- **Don't let C++ exceptions or objects with vtables cross into C#.** Catch inside the function.
- **A native crash takes down the editor.** Debug builds have Zig's safety checks, so most bugs show up
  as an error first. On Windows you can attach Visual Studio or Rider to Unity.exe; PDBs are there.
- **Give native files unique names across the project**, and don't name one after a system header
  (`math.h`, `time.h`, ...). IL2CPP copies every native file into one folder. PurrNative warns about
  both, and IL2CPP builds stop with the file names instead of failing somewhere deep in the compiler.

## purrnative.json

Every field is optional. The defaults come from the folder name (`PhysicsWorld` gives `physics_world`):

| Field | Default |
|---|---|
| `name` | folder name in snake_case: `physics_world` (`physics_world.dll`) |
| `className` | `PhysicsWorld` |
| `stripPrefix` | `physics_world_` (removed from C names) |
| `namespace` | none |
| `headers` | every header in the folder |
| `bindingsPath` | `PhysicsWorld.g.cs` in the folder |
| `pluginsPath` | `Plugins` in the folder |
| `flags` | extra Zig compiler flags, e.g. `["-DFAST_MATH=1"]` |

The generated `.g.cs` uses function pointers, so its assembly needs "Allow unsafe code". The Create
menu adds an `.asmdef` for that.

## Tools > PurrNative

Everything happens on its own. The menu is for forcing it:

- **Rebuild All**
- **Build Release Binaries (for Mono builds)**: Windows x64/arm64, Linux x64/arm64 (glibc 2.17+) and a
  universal macOS dylib, all from any machine
- **Install Zig**, **Set Zig Path...** (cancel to go back to the automatic one), **Auto Hot Reload**, **Status**

Zig is pinned to the version in `Editor/Toolchain/zig-version.txt` and installed per user in
`%LOCALAPPDATA%\PurrNative\zig` (Windows), `~/Library/Caches/PurrNative/zig` (macOS) or
`~/.cache/PurrNative/zig` (Linux). The `PURRNATIVE_ZIG` environment variable overrides it.

## Determinism

The Zig builds use `-ffp-contract=off` so `a*b+c` isn't silently fused. IL2CPP uses its own flags, so if
you need bit-identical floats between Mono and IL2CPP builds, also add `#pragma clang fp contract(off)`
(clang) or `#pragma fp_contract(off)` (MSVC) to your sources.

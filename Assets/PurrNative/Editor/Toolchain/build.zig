//! Generic PurrNative build script, driven entirely by -D options from the Unity editor
//! (see PurrNative.Editor.ZigBuild). It builds one shared library for one or more targets.
//!
//!   zig build --build-file build.zig --prefix <out> --cache-dir <cache> \
//!     -Dname=mylib -Droot=<abs source dir> -Dsrc=a.cpp -Dsrc=b.c \
//!     -Dplatform=x86_64-windows-gnu@win-x64 -Dplatform=x86_64-linux-gnu.2.17@linux-x64 \
//!     -Doptimize=ReleaseFast [-Dflag=-DFOO=1] [-Dinclude=<abs dir>]
//!
//! Each platform is "<zig target triple>@<output subfolder>"; outputs land in <prefix>/<subfolder>/.
//! Pinned to the Zig version in zig-version.txt; the build API changes between Zig releases.

const std = @import("std");

/// Flags applied to every translation unit. fp-contract=off keeps float results identical
/// across compilers (no silent FMA fusion), which matters for deterministic simulation.
const common_flags = [_][]const u8{ "-ffp-contract=off", "-fvisibility=hidden", "-Wall" };
const cpp_flags = [_][]const u8{"-std=c++20"};
const c_flags = [_][]const u8{"-std=c17"};

pub fn build(b: *std.Build) !void {
    const optimize = b.standardOptimizeOption(.{});
    const name = b.option([]const u8, "name", "Library name (without lib prefix or extension)") orelse
        return fail("missing -Dname");
    const root = b.option(std.Build.LazyPath, "root", "Absolute directory that -Dsrc paths are relative to") orelse
        return fail("missing -Droot");
    const sources = b.option([]const []const u8, "src", "Source file, relative to -Droot (repeatable)") orelse
        return fail("missing -Dsrc");
    const platforms = b.option([]const []const u8, "platform", "<triple>@<outdir> (repeatable)") orelse
        return fail("missing -Dplatform");
    const extra_flags = b.option([]const []const u8, "flag", "Extra compiler flag (repeatable)") orelse &.{};
    const includes = b.option([]const []const u8, "include", "Extra include directory (repeatable)") orelse &.{};

    var c_files: std.ArrayList([]const u8) = .empty;
    var cpp_files: std.ArrayList([]const u8) = .empty;
    for (sources) |src| {
        if (std.mem.endsWith(u8, src, ".c")) {
            try c_files.append(b.allocator, src);
        } else {
            try cpp_files.append(b.allocator, src);
        }
    }

    const c_all = try std.mem.concat(b.allocator, []const u8, &.{ &common_flags, &c_flags, extra_flags });
    const cpp_all = try std.mem.concat(b.allocator, []const u8, &.{ &common_flags, &cpp_flags, extra_flags });

    for (platforms) |platform| {
        const at = std.mem.indexOfScalar(u8, platform, '@') orelse
            return fail(b.fmt("-Dplatform must be <triple>@<outdir>, got '{s}'", .{platform}));
        const triple = platform[0..at];
        const out_dir = platform[at + 1 ..];

        const query = std.Target.Query.parse(.{ .arch_os_abi = triple }) catch |err|
            return fail(b.fmt("bad target triple '{s}': {t}", .{ triple, err }));
        const target = b.resolveTargetQuery(query);

        const module = b.createModule(.{
            .target = target,
            .optimize = optimize,
            .link_libc = true,
            .link_libcpp = cpp_files.items.len > 0,
            .pic = true,
            // Release binaries ship without debug info; Debug keeps it for the native debugger.
            .strip = optimize != .debug,
        });
        module.addIncludePath(root);
        for (includes) |inc| module.addIncludePath(.{ .cwd_relative = inc });
        if (c_files.items.len > 0) module.addCSourceFiles(.{ .root = root, .files = c_files.items, .flags = c_all });
        if (cpp_files.items.len > 0) module.addCSourceFiles(.{ .root = root, .files = cpp_files.items, .flags = cpp_all });

        const lib = b.addLibrary(.{ .linkage = .dynamic, .name = name, .root_module = module });
        const dir: std.Build.InstallDir = .{ .custom = out_dir };
        const install = b.addInstallArtifact(lib, .{
            .dest_dir = .{ .override = dir },
            .pdb_dir = if (target.result.os.tag == .windows and optimize == .debug) .{ .override = dir } else .disabled,
            .implib_dir = .disabled,
            .h_dir = .disabled,
            .dylib_symlinks = false,
        });
        b.getInstallStep().dependOn(&install.step);
    }
}

fn fail(msg: []const u8) error{InvalidBuildOptions} {
    std.log.err("{s}", .{msg});
    return error.InvalidBuildOptions;
}

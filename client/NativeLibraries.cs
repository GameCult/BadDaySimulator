using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Godot;
using Ymir.Box3D;

namespace BadDay.Client;

/// <summary>
/// Finds native libraries (<c>ymir_box3d</c>, <c>thing_ffi</c>) and bundled runtime assets (<c>fonts/</c>).
/// Godot loads game assemblies into its own load context, so the default probing does not look beside them.
/// A run from the editor or <c>--path</c> loads from the project's build directory; an exported run from
/// the data folder Godot puts beside the executable.
/// </summary>
internal static class NativeLibraries
{
    private const string YmirLibrary = "ymir_box3d";
    private const string ThingLibrary = "thing_ffi";

#pragma warning disable CA2255 // application code: the resolver must exist before the first DllImport
    [ModuleInitializer]
    internal static void Register()
    {
        NativeLibrary.SetDllImportResolver(typeof(Box3DSoaWorld).Assembly, Resolve);
        NativeLibrary.SetDllImportResolver(typeof(NativeLibraries).Assembly, Resolve);
    }

    internal static string RuntimeDirectory() =>
        !string.IsNullOrEmpty(AppContext.BaseDirectory) && Directory.Exists(AppContext.BaseDirectory)
            ? AppContext.BaseDirectory
            : OS.HasFeature("template")
                ? Path.Combine(Path.GetDirectoryName(OS.GetExecutablePath())!, $"data_BadDay.Client_{Platform()}_{Arch()}")
                : ProjectSettings.GlobalizePath("res://.godot/mono/temp/bin/Debug");

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        string? fileName = name switch
        {
            YmirLibrary => PlatformFileName(YmirLibrary),
            ThingLibrary => PlatformFileName(ThingLibrary),
            _ => null,
        };
        if (fileName is null) return IntPtr.Zero;
        string path = Path.Combine(RuntimeDirectory(), fileName);
        return File.Exists(path) && NativeLibrary.TryLoad(path, out var handle) ? handle : IntPtr.Zero;
    }

    private static string PlatformFileName(string baseName) =>
        OperatingSystem.IsWindows() ? $"{baseName}.dll"
        : OperatingSystem.IsMacOS() ? $"lib{baseName}.dylib"
        : $"lib{baseName}.so";

    private static string Platform() =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linuxbsd";

    private static string Arch() =>
        RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x86_64";
}

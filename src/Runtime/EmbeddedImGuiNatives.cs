using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace VSDirector.Runtime;

/// <summary>
/// Native ImGui libraries for the build that has VSImGui merged into VSDirectorFork.dll.
/// The merge tool (tools/ImGuiMerge) stores the cimgui libraries as compressed resources in
/// the assembly and rewrites <c>VSImGui.NativesLoader.Load</c> to call <see cref="Load"/>, so
/// the mod zip holds a single DLL. The libraries are unpacked to the game cache under
/// prefixed names and bound to this assembly's P/Invokes with a DllImport resolver. A
/// standalone VSImGui loaded in the same game keeps its own copies, so the two ImGui
/// contexts never share native state.
/// </summary>
public static class EmbeddedImGuiNatives
{
    public enum LoadState
    {
        /// <summary>Not a merged build, or VSImGui has not started yet.</summary>
        NotAttempted,
        Loaded,
        Failed,
    }

    internal const string ResourcePrefix = "vsdirectorfork.natives/";
    private const string FilePrefix = "vsdirectorfork_";

    private static readonly string[] Libraries = ["cimgui", "cimguizmo", "cimnodes", "cimplot"];
    private static readonly Dictionary<string, IntPtr> Handles = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();
    private static bool resolverInstalled;

    public static LoadState State { get; private set; } = LoadState.NotAttempted;

    /// <summary>
    /// Replaces VSImGui's own loader, which reads the libraries from the mod's native folder.
    /// Signature must match <c>VSImGui.NativesLoader.Load(ILogger, ModSystem)</c>.
    /// </summary>
    public static bool Load(ILogger logger, ModSystem mod)
    {
        lock (Gate)
        {
            if (State == LoadState.Loaded) return true;
            try
            {
                LoadAll(logger);
                State = LoadState.Loaded;
                return true;
            }
            catch (Exception exception)
            {
                State = LoadState.Failed;
                logger.Error("VS Director Fork: could not load the bundled ImGui native libraries; the workspace is unavailable. {0}", exception);
                return false;
            }
        }
    }

    private static void LoadAll(ILogger logger)
    {
        Assembly assembly = typeof(EmbeddedImGuiNatives).Assembly;
        (string platform, string extension) = Platform();
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "0";
        version = string.Concat(version.Split(Path.GetInvalidFileNameChars()));
        string directory = Path.Combine(GamePaths.Cache, "vsdirectorfork-natives", version, platform);
        Directory.CreateDirectory(directory);

        foreach (string library in Libraries)
        {
            string resource = $"{ResourcePrefix}{platform}/{library}{extension}";
            using Stream? compressed = assembly.GetManifestResourceStream(resource)
                ?? throw new FileNotFoundException($"Resource '{resource}' is missing; this platform ({RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}) is not bundled.");
            using var inflate = new DeflateStream(compressed, CompressionMode.Decompress);
            using var bytes = new MemoryStream();
            inflate.CopyTo(bytes);

            string path = Path.Combine(directory, FilePrefix + library + extension);
            WriteIfChanged(path, bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
            Handles[library] = NativeLibrary.Load(path);
        }

        if (!resolverInstalled)
        {
            NativeLibrary.SetDllImportResolver(assembly, Resolve);
            resolverInstalled = true;
        }

        logger.Notification("VS Director Fork: loaded bundled ImGui native libraries from {0}", GamePaths.RemoveUsername(directory));
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        string name = Path.GetFileNameWithoutExtension(libraryName);
        if (name.StartsWith("lib", StringComparison.Ordinal)) name = name[3..];
        return Handles.TryGetValue(name, out IntPtr handle) ? handle : IntPtr.Zero;
    }

    private static (string Platform, string Extension) Platform()
    {
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        if (OperatingSystem.IsWindows() && architecture == Architecture.X64) return ("win", ".dll");
        if (OperatingSystem.IsLinux() && architecture == Architecture.X64) return ("linux", ".so");
        if (OperatingSystem.IsMacOS()) return (architecture == Architecture.Arm64 ? "macarm" : "mac", ".dylib");
        throw new PlatformNotSupportedException($"No bundled ImGui libraries for {RuntimeInformation.OSDescription} {architecture}.");
    }

    /// <summary>
    /// Leaves an identical file alone: another game instance may have it loaded, and on
    /// Windows a loaded library cannot be overwritten.
    /// </summary>
    private static void WriteIfChanged(string path, ReadOnlySpan<byte> content)
    {
        if (File.Exists(path))
        {
            byte[] existing = File.ReadAllBytes(path);
            if (content.SequenceEqual(existing)) return;
        }

        string temporary = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllBytes(temporary, content.ToArray());
        File.Move(temporary, path, overwrite: true);
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace FretStudio.Services;

// ONNX Runtime links the desktop Visual C++ runtime. On a Windows 11 PC
// without the system-wide redist, borrow the installed Microsoft framework
// package during native library resolution. Never install or copy a DLL.
internal sealed class WindowsRuntime : IDisposable
{
    const string Family = "Microsoft.VCLibs.140.00.UWPDesktop_8wekyb3d8bbwe";
    nint dependency,
        context;

    [DllImport("kernelbase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern int TryCreatePackageDependency(
        nint user,
        string family,
        ulong version,
        uint architectures,
        uint lifetime,
        nint artifact,
        uint options,
        out nint id
    );

    [DllImport("kernelbase.dll", ExactSpelling = true)]
    static extern int AddPackageDependency(nint id, int rank, uint options, out nint handle, out nint name);

    [DllImport("kernelbase.dll", ExactSpelling = true)]
    static extern void RemovePackageDependency(nint handle);

    [DllImport("kernelbase.dll", ExactSpelling = true)]
    static extern void DeletePackageDependency(nint id);

    [DllImport("kernel32.dll")]
    static extern nint GetProcessHeap();

    [DllImport("kernel32.dll")]
    static extern bool HeapFree(nint heap, uint options, nint allocation);

    WindowsRuntime() { }

    // Some Windows installations have a different onnxruntime.dll in
    // System32. Passing an older API table to the managed bindings can
    // crash the process before the client can report a driver problem.
    static readonly Lazy<nint> InferenceLibrary = new(LoadInference);

    internal static void InitializeInference()
    {
        _ = InferenceLibrary.Value;
        OrtEnv.Instance().DisableTelemetryEvents();
    }

    static nint LoadInference()
    {
        var assembly = typeof(OrtEnv).Assembly;
        // The single-file build extracts both managed and native libraries
        // together (IncludeAllContentForSelfExtract). SDK builds use RIDs.
        string root = AppContext.BaseDirectory;
        const string dll = "onnxruntime.dll";
        string path = Path.Combine(root, dll);
        if (!File.Exists(path))
        {
            string rid = "win-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            path = Path.Combine(root, "runtimes", rid, "native", dll);
        }
        if (!File.Exists(path))
            throw new DllNotFoundException(dll);
        var version = FileVersionInfo.GetVersionInfo(path);
        var bindings = assembly.GetName().Version!;
        if (version.FileMajorPart != bindings.Major || version.FileMinorPart != bindings.Minor)
            throw new BadImageFormatException(dll);

        nint handle = NativeLibrary.Load(
            path,
            assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories
        );
        OrtEnv.DisableDllImportResolver = true;
        NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => name is "onnxruntime" or dll ? handle : 0);
        return handle;
    }

    internal static WindowsRuntime? Resolve(bool checkSystem = true)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return null;
        if (
            checkSystem
            && new[] { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll" }.All(name =>
                File.Exists(Path.Combine(Environment.SystemDirectory, name))
            )
        )
            return null;
        var runtime = new WindowsRuntime();
        try
        {
            // Zero requests the current user's process architecture and
            // process lifetime. The OS picks the installed package version.
            if (TryCreatePackageDependency(0, Family, 0, 0, 0, 0, 0, out runtime.dependency) < 0)
                return null;
            int hr = AddPackageDependency(runtime.dependency, 0, 0, out runtime.context, out nint name);
            if (name != 0)
                HeapFree(GetProcessHeap(), 0, name);
            if (hr >= 0)
                return runtime;
        }
        catch (EntryPointNotFoundException) { }
        runtime.Dispose();
        return null;
    }

    public void Dispose()
    {
        if (context != 0)
            RemovePackageDependency(context);
        if (dependency != 0)
        {
            DeletePackageDependency(dependency);
            HeapFree(GetProcessHeap(), 0, dependency);
        }
        dependency = context = 0;
    }
}

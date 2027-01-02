using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace FretStudio.Services;

internal sealed class InferenceUnavailable(string message, Exception? inner = null) : IOException(message, inner);

// DirectML takes the *original* DXGI adapter index. On hybrid laptops the
// display adapter at index 0 can be the integrated GPU. Prefer dedicated
// video memory and never select WARP, a remote adapter, or a CPU provider.
internal readonly record struct InferenceDevice(int Index, string Name, ulong Dedicated)
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct AdapterInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Name;
        public uint Vendor,
            Device,
            Subsystem,
            Revision;
        public nuint Dedicated,
            DedicatedSystem,
            Shared;
        public long Luid;
        public uint Flags;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    static extern int CreateDXGIFactory1(in Guid iid, out nint factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int EnumAdapters1(nint self, uint index, out nint adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetDesc1(nint self, out AdapterInfo info);

    static T Method<T>(nint instance, int slot)
        where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(
            Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size)
        );

    internal static InferenceDevice Choose(IEnumerable<InferenceDevice> devices)
    {
        InferenceDevice? best = null;
        foreach (var device in devices)
            if (
                device.Accelerated
                && (
                    best == null
                    || device.Dedicated > best.Value.Dedicated
                    || device.Dedicated == best.Value.Dedicated && device.Index < best.Value.Index
                )
            )
                best = device;
        return best ?? throw new InferenceUnavailable("没有可用的硬件显卡。请检查显卡驱动。识谱没有切换到 CPU。");
    }

    internal static List<InferenceDevice> Available()
    {
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        Marshal.ThrowExceptionForHR(CreateDXGIFactory1(in iid, out var factory));
        try
        {
            List<InferenceDevice> devices = [];
            var enumerate = Method<EnumAdapters1>(factory, 12);
            for (uint i = 0; ; i++)
            {
                int hr = enumerate(factory, i, out var adapter);
                if (hr == unchecked((int)0x887A0002))
                    break; // DXGI_ERROR_NOT_FOUND
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    if (Method<GetDesc1>(adapter, 10)(adapter, out var info) >= 0 && (info.Flags & 3) == 0)
                        devices.Add(new((int)i, info.Name.Trim(), info.Dedicated));
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
            return devices;
        }
        finally
        {
            Marshal.Release(factory);
        }
    }

    internal static InferenceDevice Select()
    {
        try
        {
            return Choose(Available());
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw new InferenceUnavailable("无法读取显卡信息。请检查 DirectX 12 驱动。识谱没有切换到 CPU。", ex);
        }
    }

    // Only the explicit reference benchmark may request CPU execution.
    // The client always calls Select() and fails closed on GPU errors.
    internal static InferenceDevice Reference => new(-1, "CPU", 0);
    internal bool Accelerated => Index >= 0;

    internal InferenceSession Open(string model)
    {
        using var runtime = WindowsRuntime.Resolve();
        WindowsRuntime.InitializeInference();
        using var options = Options(model == "GuitarSeparation");
        using var resource = typeof(InferenceDevice).Assembly.GetManifestResourceStream(model)
            ?? throw new InvalidDataException("缺少本地识谱模型。");
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)resource.Length));
        resource.ReadExactly(bytes);
        return new InferenceSession(bytes, options);
    }

    internal SessionOptions Options(bool separation)
    {
        var options = new SessionOptions
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            EnableMemoryPattern = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        try
        {
            options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
            if (!Accelerated)
            {
                options.EnableCpuMemArena = false;
                return options;
            }
            options.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
            if (separation)
                options.AddSessionConfigEntry("ep.dml.disable_graph_fusion", "1");
            options.AppendExecutionProvider_DML(Index);
            return options;
        }
        catch
        {
            options.Dispose();
            throw;
        }
    }
}

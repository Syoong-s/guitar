using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;

internal static partial class Program
{
    // Optional interactive-Windows test. Isolate the test thread's windows on
    // a temporary desktop. Never switch the input desktop or enumerate windows
    // from other applications. No folder paths or picker contents are collected.
    static class PickerTest
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern nint CreateDesktop(
            string name,
            nint device,
            nint mode,
            uint flags,
            uint access,
            nint security
        );

        [DllImport("user32.dll")]
        static extern bool CloseDesktop(nint desktop);

        [DllImport("user32.dll")]
        static extern nint GetThreadDesktop(uint thread);

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool GetUserObjectInformation(
            nint obj,
            int index,
            StringBuilder data,
            int size,
            out int required
        );

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcess(
            string path,
            StringBuilder command,
            nint processSecurity,
            nint threadSecurity,
            bool inheritHandles,
            uint flags,
            nint environment,
            string? directory,
            ref Startup startup,
            out Child child
        );

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(nint handle);

        [DllImport("kernel32.dll")]
        static extern uint WaitForSingleObject(nint handle, uint milliseconds);

        [DllImport("kernel32.dll")]
        static extern bool GetExitCodeProcess(nint handle, out int code);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Startup
        {
            public int Size;
            public string? Reserved,
                Desktop,
                Title;
            public int X,
                Y,
                Width,
                Height,
                Columns,
                Rows,
                FillAttribute,
                Flags;
            public short ShowWindow,
                ReservedSize;
            public nint ReservedPointer,
                Input,
                Output,
                Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Child
        {
            public nint Process,
                Thread;
            public int ProcessId,
                ThreadId;
        }

        [DllImport("user32.dll")]
        static extern nint GetWindow(nint owner, uint type);

        delegate bool WindowCallback(nint window, nint data);

        [DllImport("user32.dll")]
        static extern bool EnumThreadWindows(uint thread, WindowCallback callback, nint data);

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(nint hwnd, StringBuilder text, int size);

        [DllImport("user32.dll")]
        static extern bool GetWindowRect(nint hwnd, out Rectangle bounds);

        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(nint hwnd);

        [DllImport("user32.dll")]
        static extern bool PostMessage(nint window, uint msg, nint w, nint l);

        [StructLayout(LayoutKind.Sequential)]
        struct Rectangle
        {
            public int Left,
                Top,
                Right,
                Bottom;
        }

        public static int Isolate()
        {
            const uint readWriteObjectsAndCreateWindows = 0x1 | 0x2 | 0x4 | 0x40 | 0x80;
            string name = "FretStudio-QA-" + Guid.NewGuid().ToString("N");
            var desktop = CreateDesktop(name, 0, 0, 0, readWriteObjectsAndCreateWindows, 0);
            if (desktop == 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var start = new Startup { Size = Marshal.SizeOf<Startup>(), Desktop = name };
                string program = Environment.ProcessPath!;
                string dll =
                    Path.GetFileNameWithoutExtension(program) == "dotnet"
                        ? $" \"{Environment.GetCommandLineArgs()[0]}\""
                        : "";
                var args = new StringBuilder($"\"{program}\"{dll} . native-only");
                if (!CreateProcess(program, args, 0, 0, true, 0, 0, null, ref start, out var child))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                CloseHandle(child.Thread);
                try
                {
                    if (
                        WaitForSingleObject(child.Process, 100000) != 0
                        || !GetExitCodeProcess(child.Process, out int code)
                    )
                        return 3;
                    return code;
                }
                finally
                {
                    CloseHandle(child.Process);
                }
            }
            finally
            {
                CloseDesktop(desktop);
            }
        }

        public static void CheckIsolation()
        {
            var desktop = GetThreadDesktop(GetCurrentThreadId());
            var name = new StringBuilder(128);
            Check(
                GetUserObjectInformation(desktop, 2, name, 256, out _)
                    && name.ToString().StartsWith("FretStudio-QA-"),
                "Pickers require their own test desktop"
            );
        }

        static void Test(string title, string button, Action? open = null)
        {
            var owner = new WindowInteropHelper(w).Handle;
            uint ui = GetCurrentThreadId();
            var cancel = Task.Run(() =>
            {
                var time = Stopwatch.StartNew();
                while (time.Elapsed.TotalSeconds < 15)
                {
                    Thread.Sleep(60);
                    nint popup = 0;
                    EnumThreadWindows(
                        ui,
                        (handle, _) =>
                        {
                            if (handle == owner || !IsWindowVisible(handle))
                                return true;
                            GetWindowThreadProcessId(handle, out uint pid);
                            if (pid != Environment.ProcessId)
                                return true;
                            var text = new StringBuilder(128);
                            GetWindowText(handle, text, text.Capacity);
                            if (text.ToString() != title)
                                return true;
                            popup = handle;
                            return false;
                        },
                        0
                    );
                    if (popup == 0 || !GetWindowRect(popup, out var r))
                        continue;
                    int width = r.Right - r.Left,
                        height = r.Bottom - r.Top;
                    if (width < 250 || height < 170)
                        continue;
                    Thread.Sleep(200);
                    if (GetWindow(popup, 4) != owner)
                        continue;
                    if (!PostMessage(popup, 0x0010, 0, 0))
                        continue;
                    Console.WriteLine($"PASS native {title} {width}x{height}");
                    return;
                }
                Console.Error.WriteLine("Timed out opening " + title);
                Environment.Exit(2);
            });
            string before = w.ModalTitle;
            if (open == null)
                Click(button);
            else
                open();
            cancel.GetAwaiter().GetResult();
            Check(w.ModalTitle == before, "native cancel returned to an unexpected panel");
            w.CloseModal();
        }

        public static void Run()
        {
            w.ImportDialog();
            Test("选择音乐", "专业识谱");
            w.ImportDialog();
            Test("选择音乐", "标准识谱");
            w.ImportDialog();
            Test("选择音乐", "快速识谱");
            w.ImportDialog();
            Test("选择曲谱", "打开已有曲谱");
            w.ExportDialog(w.Song!);
            Test("导出弦页曲谱", "选择位置");
            w.ImportDialog();
            var pair = FretStudio.MainWindow.CreatePartsDialog("演示 / 双轨");
            Check(
                pair.FilterIndex == 1
                    && pair.Filter.StartsWith("按谱生成")
                    && pair.Filter.Contains("|分离原声")
                    && pair.FileName.EndsWith(".zip")
                    && !pair.FileName.Contains('/'),
                "score-derived WAVs are the default"
            );
            Test("导出双轨", "", () => pair.ShowDialog(w));
            w.SettingsDialog();
            Test("选择曲谱保存目录", "更改目录");
            w.Recover(new IOException("无可用曲谱库"));
            Test("选择曲谱库目录", "选择目录");
        }
    }
}

namespace FretStudio;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Theme.Apply(false);
        // Portable installations keep their library location next to the executable.
        var options = e.Args.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var home = options.Contains("--portable")
            ? Path.Combine(
                Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
                "FretStudioData"
            )
            : null;
        var window = new MainWindow(home);
        if (options.Contains("--minimized"))
            window.WindowState = WindowState.Minimized;
        DispatcherUnhandledException += (_, args) =>
        {
            // File systems and audio devices may disappear while the app is open.
            if (
                args.Exception
                is IOException
                    or InvalidDataException
                    or UnauthorizedAccessException
                    or NotSupportedException
                    or System.Text.Json.JsonException
                    or System.ComponentModel.Win32Exception
            )
            {
                args.Handled = true;
                window.ReportFailure(args.Exception);
            }
        };
        MainWindow = window;
        window.Show();
    }
}

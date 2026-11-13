using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Ronet.Network;

namespace ronet111;

public partial class App : Application
{
    internal const string PortableMarker = "ronet111.portable";

    /// <summary>Старое общее хранилище и место указателя install.json: %LOCALAPPDATA%/ronet111.</summary>
    internal static string LegacyDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ronet111");

    /// <summary>Папка с exe (для portable-лаунчера — папка лаунчера, а не временной распаковки).</summary>
    internal static string ApplicationDirectory { get; } = ResolveApplicationDirectory();

    /// <summary>Если рядом с exe лежит маркер ronet111.portable - данные в папке data рядом с exe, иначе в %LOCALAPPDATA%/ronet111.</summary>
    internal static string DataDirectory { get; } = File.Exists(Path.Combine(ApplicationDirectory, PortableMarker))
        ? Path.Combine(ApplicationDirectory, "data")
        : LegacyDataDirectory;

    private static string ResolveApplicationDirectory()
    {
        try
        {
            var launcher = PortableLauncher;
            var dir = launcher is not null ? Path.GetDirectoryName(Path.GetFullPath(launcher)) : null;
            return dir ?? Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        }
        catch { return Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory); }
    }
    internal static string EngineStorage => Path.Combine(DataDirectory, "zapret");
    internal static string BundledEngine => Path.Combine(AppContext.BaseDirectory, "zapret");
    internal static string? PortableLauncher => Path.GetFileName(Environment.ProcessPath)
        ?.Equals(EngineBroker.PortableAppName, StringComparison.OrdinalIgnoreCase) == true
        ? Environment.GetEnvironmentVariable("SVFIXER_PORTABLE_LAUNCHER") : null;

    /// <summary>Сюда пишется текст любой ошибки, из-за которой программа упала (не зависит от DataDirectory).</summary>
    internal static string CrashLog { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SV-FIXER-PC", "crash.log");

    private static bool brokerMode;

    internal static void LogCrash(object? error, string where)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLog)!);
            var info = new FileInfo(CrashLog);
            if (info.Exists && info.Length > 512 * 1024) info.Delete();
            File.AppendAllText(CrashLog,
                $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {where} v{typeof(App).Assembly.GetName().Version} " +
                $"{Environment.OSVersion.VersionString} broker={brokerMode}{Environment.NewLine}{error}{Environment.NewLine}");
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    public App()
    {
        // Последний рубеж: вместо системного окна «Исключение неизвестное программное исключение (0xe0434352)»
        // сохраняем текст ошибки в crash.log и показываем понятное сообщение.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash(args.ExceptionObject, "unhandled");
            if (!brokerMode)
            {
                string message = (args.ExceptionObject as Exception)?.Message ?? "Неизвестная ошибка";
                MessageBoxW(IntPtr.Zero,
                    $"SV FIXER PC столкнулся с ошибкой и будет закрыт:\n\n{message}\n\nПодробности сохранены в файл:\n{CrashLog}\n\nОтправь этот файл автору.",
                    "SV FIXER PC", 0x10 /* MB_ICONERROR */);
            }
            Environment.Exit(1);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash(args.Exception, "unobserved task");
            args.SetObserved();
        };
    }
    internal static string EngineLauncher => PortableLauncher ?? Path.Combine(AppContext.BaseDirectory, "ronet111.exe");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Hardware rendering maps the GPU drivers into the process (over 100 MB on NVIDIA + Intel laptops).
        // Nothing animates at rest anymore, so the software renderer costs no CPU and keeps memory near 50 MB.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        if (e.Args.FirstOrDefault() == EngineBroker.Mode)
        {
            brokerMode = true;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // Помощник WinDivert работает с правами администратора без окна: любая его ошибка — тихий выход
            // с записью в crash.log, а не падение процесса (основное окно увидит, что помощник отключился).
            DispatcherUnhandledException += (_, args) =>
            {
                args.Handled = true;
                LogCrash(args.Exception, "broker dispatcher");
                Shutdown(1);
            };
            int code;
            try { code = await EngineBroker.RunAsync(e.Args, EngineStorage, BundledEngine); }
            catch (Exception error)
            {
                LogCrash(error, "broker");
                code = 1;
            }
            Shutdown(code);
            return;
        }

        bool showingError = false;
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            Trace.WriteLine(args.Exception);
            LogCrash(args.Exception, "dispatcher");
            if (showingError) return; // ошибка внутри окна ошибки не должна уронить программу
            showingError = true;
            try { Dialog.ShowMessage(args.Exception.Message, "Непредвиденная ошибка"); }
            catch (Exception dialogError) { LogCrash(dialogError, "error dialog"); }
            finally { showingError = false; }
        };

        if (e.Args.Contains("--uninstall"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (!SingleInstance.IsRunning || (Dialog.Ask("SV FIXER PC сейчас запущен. Закрыть его и удалить?", "Удаление SV FIXER PC")
                && SingleInstance.CloseRunning()))
                Installation.Uninstall();
            Shutdown(0);
            return;
        }

        var launcher = PortableLauncher;
        if (launcher is not null && !e.Args.Contains("--portable"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (!HandlePortableInstall(launcher, e.Args))
            {
                Shutdown(0);
                return;
            }
        }
        else if (launcher is not null)
        {
            Installation.CleanupOld();
        }

        // Повторный запуск (ярлык, exe) не плодит второе окно и второй значок: показываем уже запущенную копию.
        if (!SingleInstance.TryClaim())
        {
            SingleInstance.ShowRunning();
            Shutdown(0);
            return;
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var window = new MainWindow();
        MainWindow = window;
        SingleInstance.Listen(() => Dispatcher.BeginInvoke(window.ShowFromOutside), () => Dispatcher.BeginInvoke(window.QuitFromOutside));
        window.Show();
    }

    /// <summary>true — продолжить обычный запуск; false — приложение уже передало управление и должно выйти.</summary>
    private bool HandlePortableInstall(string launcher, string[] args)
    {
        string? installed = Installation.InstalledExe;
        if (installed is not null)
        {
            bool self = string.Equals(Path.GetFullPath(installed), Path.GetFullPath(launcher), StringComparison.OrdinalIgnoreCase);
            // Старый апдейтер заменил ronet111.exe на месте: переносим установку на новое имя и запускаем SV-FIXER-PC.exe.
            bool legacyName = self && Path.GetFileName(launcher).Equals(Installation.LegacyExeName, StringComparison.OrdinalIgnoreCase);
            if (self && !legacyName)
            {
                Installation.CleanupOld();
                return true;
            }
            var have = Installation.InstalledVersion;
            bool update = legacyName || have is null || Installation.CurrentVersion > have;
            if (!update && SingleInstance.IsRunning)
            {
                SingleInstance.ShowRunning();
                return false;
            }
            if (update)
            {
                if (SingleInstance.IsRunning)
                {
                    if (!Dialog.Ask($"Запущена старая версия SV FIXER PC. Закрыть её и обновить до {Installation.CurrentVersion}?", "Обновление SV FIXER PC")
                        || !SingleInstance.CloseRunning())
                    {
                        SingleInstance.ShowRunning();
                        return false;
                    }
                }
                try { Installation.Update(); }
                catch (Exception ex)
                {
                    Dialog.ShowMessage(ex.Message, "Не получилось обновить");
                }
                // После обновления имя файла могло смениться (ronet111.exe -> SV-FIXER-PC.exe): запускаем свежий.
                installed = Installation.InstalledExe ?? installed;
            }
            StartInstalled(installed, args);
            return false;
        }

        if (File.Exists(Path.Combine(ApplicationDirectory, PortableMarker)) && Installation.AdoptSelf(launcher))
        {
            Installation.CleanupOld();
            return true;
        }

        var setup = new SetupWindow();
        setup.ShowDialog();
        if (setup.Installed && (setup.InstalledExe ?? Installation.InstalledExe) is { } exe)
            StartInstalled(exe, args);
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    private static void StartInstalled(string exe, string[] args)
    {
        try
        {
            AllowSetForegroundWindow(-1); // ASFW_ANY
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal,
                WorkingDirectory = Path.GetDirectoryName(exe),
                Arguments = string.Join(" ", args.Select(a => a.Length > 0 && a.IndexOfAny([' ', '\t', '"']) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\"")),
            });
        }
        catch (Exception ex)
        {
            Dialog.ShowMessage(ex.Message, "Не получилось запустить");
        }
    }
}

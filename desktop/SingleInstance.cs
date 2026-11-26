using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;

namespace ronet111;

/// <summary>
/// Один экземпляр окна на пользователя. Мьютекс держит запущенная копия; события "show" и "quit"
/// позволяют новому запуску (ярлык, свежескачанный exe, удаление) показать её или попросить выйти.
/// </summary>
internal static class SingleInstance
{
    private const string MutexName = @"Local\SV-FIXER-PC-main";
    private const string ShowName = @"Local\SV-FIXER-PC-show";
    private const string QuitName = @"Local\SV-FIXER-PC-quit";

    private static Mutex? owned;
    private static EventWaitHandle? show, quit;

    public static bool IsRunning
    {
        get
        {
            if (owned is not null) return false;
            try
            {
                if (!Mutex.TryOpenExisting(MutexName, out var existing)) return false;
                existing.Dispose();
                return true;
            }
            catch (UnauthorizedAccessException) { return true; } // копию запустили с правами администратора
        }
    }

    public static bool TryClaim()
    {
        var mutex = new Mutex(true, MutexName, out bool created);
        if (!created)
        {
            // Брошенный мьютекс (копия упала) достаётся нам: WaitOne вернёт его без ожидания.
            try
            {
                if (!mutex.WaitOne(0))
                {
                    mutex.Dispose();
                    return false;
                }
            }
            catch (AbandonedMutexException) { }
        }
        owned = mutex;
        return true;
    }

    public static void Listen(Action onShow, Action onQuit)
    {
        show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowName);
        quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitName);
        ThreadPool.RegisterWaitForSingleObject(show, (_, _) => onShow(), null, Timeout.Infinite, false);
        ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => onQuit(), null, Timeout.Infinite, false);
    }

    public static void ShowRunning() => Signal(ShowName);

    internal static bool RequestQuit() => SignalEvent(QuitName);

    /// <summary>Просит запущенную копию выйти и ждёт до 30 секунд, пока она остановит обход и закроется.</summary>
    public static bool CloseRunning()
    {
        if (!Signal(QuitName)) return !IsRunning;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (!IsRunning)
            {
                // Лаунчер-заглушка ещё стирает временную распаковку и держит свой exe.
                Thread.Sleep(1500);
                return true;
            }
            Thread.Sleep(250);
        }
        Dialog.ShowMessage("Выйди из него через значок у часов и попробуй ещё раз.", "SV FIXER PC не закрылся");
        return false;
    }

    private static bool Signal(string name)
    {
        try { return SignalEvent(name); }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool SignalEvent(string name)
    {
        if (!EventWaitHandleAcl.TryOpenExisting(name, EventWaitHandleRights.Modify, out var handle)) return false;
        AllowSetForegroundWindow(-1); // ASFW_ANY: запущенная копия сможет вынести окно на передний план
        using (handle) return handle.Set();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}

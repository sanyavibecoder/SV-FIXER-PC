using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace ronet111;

public partial class MainWindow
{
    private readonly DiagnosticJournal journal = new(Path.Combine(DataDirectory, "journal.log"));
    private string? journalWarning;
    private int journalRevision;

    private void InitializeJournal()
    {
        JournalSummary.Text = $"До {DiagnosticJournal.DisplayLimit} последних событий. Журнал сохраняется между запусками.";
        foreach (string line in journal.Load()) Events.Items.Insert(0, line);
        if (journal.LastError is { } loadError) Events.Items.Insert(0, "Не удалось прочитать часть журнала: " + loadError);
        AddEvent($"[Запуск] SV FIXER PC {Installation.CurrentVersion}; сеанс {journal.Session}; PID {Environment.ProcessId}; " +
            $"{RuntimeInformation.OSDescription}; {RuntimeInformation.ProcessArchitecture}; администратор: {Environment.IsPrivilegedProcess}.");
        AddEvent("[Запуск] EXE: " + (App.PortableLauncher ?? Environment.ProcessPath ?? "не определён"));
    }

    private void QueueEvent(string message)
    {
        if (Volatile.Read(ref engineOperation) is { } operation)
            message = $"[Обход {operation}] " + message;
        if (!closing && Dispatcher.CheckAccess()) { AddEvent(message); return; }
        int revision = Volatile.Read(ref journalRevision);
        var entries = journal.Append(message, out string? storageError);
        // Cleanup messages must survive even after the window stops accepting UI work.
        if (!closing && !Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(() =>
            {
                if (!closing && revision == journalRevision) ShowJournalEntries(entries, storageError);
            });
    }

    private void AddEvent(string message)
    {
        var entries = journal.Append(message, out string? storageError);
        ShowJournalEntries(entries, storageError);
    }

    private void ShowJournalEntries(string[] entries, string? storageError)
    {
        foreach (string line in entries) Events.Items.Insert(0, line);
        if (storageError is not null && journalWarning != storageError)
            Events.Items.Insert(0, "[Журнал] Не удалось сохранить события: " + storageError);
        journalWarning = storageError;
        while (Events.Items.Count > DiagnosticJournal.DisplayLimit) Events.Items.RemoveAt(Events.Items.Count - 1);
    }

    private void AddFailure(string context, Exception error)
    {
        int depth = 0;
        for (Exception? current = error; current is not null && depth < 4; current = current.InnerException, depth++)
            AddEvent($"[Ошибка: {context}] {current.GetType().Name}; HRESULT 0x{current.HResult:X8}" +
                (current is Win32Exception win32 ? $"; Windows {win32.NativeErrorCode}" : "") + $"; {current.Message}");
    }

    private void ClearEvents(object sender, RoutedEventArgs e)
    {
        if (!Dialog.Ask("Удалить сохранённую историю событий?", "Очистить журнал", this)) return;
        if (!journal.Clear())
        {
            ShowJournalEntries([], "Не удалось очистить журнал. " + journal.LastError);
            return;
        }
        Interlocked.Increment(ref journalRevision);
        Events.Items.Clear();
        AddEvent("[Журнал] История очищена пользователем.");
    }
}

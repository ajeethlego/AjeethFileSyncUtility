using Microsoft.Win32.SafeHandles;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using MessageBox = System.Windows.MessageBox;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;

namespace FileSyncUtility;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<LogEntry> _entries = new();
    private readonly List<LogEntry> _sessionEntries = new();
    private CancellationTokenSource? _cancel;
    private bool _running;
    private bool _closeWhenStopped;

    public MainWindow()
    {
        InitializeComponent();
        ActivityList.ItemsSource = _entries;
        SourcePathBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        DestinationPathBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "FileSync Copy");
        RefreshLog();
    }

    private void BrowseSource_Click(object sender, RoutedEventArgs e) => ChooseFolder(SourcePathBox);
    private void BrowseDestination_Click(object sender, RoutedEventArgs e) => ChooseFolder(DestinationPathBox);

    private static void ChooseFolder(System.Windows.Controls.TextBox target)
    {
        using var dialog = new Forms.FolderBrowserDialog { UseDescriptionForTitle = true, Description = "Choose a folder", ShowNewFolderButton = true };
        if (Directory.Exists(target.Text)) dialog.SelectedPath = target.Text;
        if (dialog.ShowDialog() == Forms.DialogResult.OK) target.Text = dialog.SelectedPath;
    }

    private async void Sync_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        var sourceInput = SourcePathBox.Text.Trim();
        var destinationInput = DestinationPathBox.Text.Trim();
        if (!Directory.Exists(sourceInput)) { ShowValidation("Choose an existing source folder."); return; }
        if (string.IsNullOrWhiteSpace(destinationInput)) { ShowValidation("Choose a destination folder."); return; }

        string source, destination;
        try
        {
            source = NormalizeRoot(sourceInput);
            destination = NormalizeRoot(destinationInput);
            var resolvedSource = ResolveActualPath(source);
            var resolvedDestination = ResolveActualPath(destination);
            if (PathsOverlap(resolvedSource, resolvedDestination)) { ShowValidation("Source and destination cannot be the same or inside one another."); return; }
            if (IsReparsePoint(source)) { ShowValidation("The selected source is a symbolic link or junction. Choose its actual folder path."); return; }
            if (Directory.Exists(destination) && IsReparsePoint(destination)) { ShowValidation("The selected destination is a symbolic link or junction. Choose its actual folder path."); return; }
        }
        catch (Exception ex) { ShowValidation($"These folder paths could not be used: {ex.Message}"); return; }

        bool destinationHasItems;
        try { destinationHasItems = Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any(); }
        catch (Exception ex) { ShowValidation($"The destination could not be read: {ex.Message}"); return; }
        if (destinationHasItems)
        {
            var answer = MessageBox.Show("This will add missing files to the destination and delete files that are not in the source. Existing files with the same relative path will be kept. Continue?", "Confirm destination changes", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        _sessionEntries.Clear();
        _entries.Clear();
        RefreshLog();
        _cancel = new CancellationTokenSource();
        SetRunning(true);
        StatusText.Text = "Scanning folders…";
        RunNoteText.Text = "Checking both folder trees before making changes.";
        SyncProgress.Value = 0; PercentText.Text = "0%"; CountText.Text = "0 / 0 files copied";
        var progress = new Progress<SyncProgress>(UpdateProgress);
        try
        {
            var result = await Task.Run(() => SyncEngine.Run(source, destination, progress, _cancel.Token));
            StatusText.Text = result.Cancelled ? "Sync cancelled" : result.Failures > 0 ? "Finished with errors" : "Sync complete";
            RunNoteText.Text = result.Cancelled ? "The sync stopped. Completed destination changes were kept." : result.Failures > 0 ? "Review the failed items below; copyable paths are available." : "Destination now matches the source.";
            AddLog("INFO", $"Session finished: {result.Copied} copied, {result.Deleted} deleted, {result.Failures} failed.");
            if (!result.Cancelled) { SyncProgress.Value = 100; PercentText.Text = "100%"; }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Sync cancelled";
            RunNoteText.Text = "The sync stopped before making destination changes.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Sync stopped";
            RunNoteText.Text = "No further changes were made. Review the activity log.";
            AddLog("FAILED", ex.Message);
        }
        finally
        {
            _cancel?.Dispose(); _cancel = null; SetRunning(false); RefreshLog();
            if (_closeWhenStopped) { _closeWhenStopped = false; Close(); }
        }
    }

    private void UpdateProgress(SyncProgress p)
    {
        SyncProgress.Value = p.Percent;
        PercentText.Text = $"{p.Percent:0}%";
        CountText.Text = $"{p.Copied} / {p.SourceFileCount} files copied";
        StatusText.Text = p.Status;
        RunNoteText.Text = p.Detail;
        if (p.Log is not null) AddLog(p.Log.Value.Kind, p.Log.Value.Path);
    }

    private void AddLog(string kind, string path)
    {
        var color = kind switch
        {
            "COPIED" => new SolidColorBrush(Color.FromRgb(22, 125, 115)),
            "DELETED" => new SolidColorBrush(Color.FromRgb(173, 105, 36)),
            "FAILED" => new SolidColorBrush(Color.FromRgb(181, 61, 61)),
            _ => new SolidColorBrush(Color.FromRgb(100, 116, 139))
        };
        _sessionEntries.Insert(0, new LogEntry(kind, path, color));
        if (kind == "COPIED") LogSummaryText.Text = $"{_sessionEntries.Count(x => x.Kind == "COPIED")} copied · {_sessionEntries.Count(x => x.Kind == "DELETED")} deleted · {_sessionEntries.Count(x => x.Kind == "FAILED")} failed";
        else RefreshSummary();
        RefreshLog();
    }

    private void RefreshSummary() => LogSummaryText.Text = $"{_sessionEntries.Count(x => x.Kind == "COPIED")} copied · {_sessionEntries.Count(x => x.Kind == "DELETED")} deleted · {_sessionEntries.Count(x => x.Kind == "FAILED")} failed";

    private void RefreshLog()
    {
        var filter = AllTab?.IsChecked == true ? null : CopiedTab?.IsChecked == true ? "COPIED" : DeletedTab?.IsChecked == true ? "DELETED" : FailedTab?.IsChecked == true ? "FAILED" : null;
        _entries.Clear();
        foreach (var entry in _sessionEntries.Where(x => filter is null || x.Kind == filter)) _entries.Add(entry);
        if (_sessionEntries.Count == 0) LogSummaryText.Text = "Session activity appears here";
    }

    private void LogTab_Changed(object sender, RoutedEventArgs e) => RefreshLog();
    private void Cancel_Click(object sender, RoutedEventArgs e) => _cancel?.Cancel();
    private void SetRunning(bool value) { _running = value; SyncButton.IsEnabled = !value; CancelButton.IsEnabled = value; SourcePathBox.IsEnabled = !value; DestinationPathBox.IsEnabled = !value; }
    private void ShowValidation(string message) { StatusText.Text = "Needs attention"; RunNoteText.Text = message; MessageBox.Show(message, "Check sync locations", MessageBoxButton.OK, MessageBoxImage.Information); }

    private static string NormalizeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        return string.Equals(full, root, StringComparison.OrdinalIgnoreCase) ? root : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool PathsOverlap(string a, string b)
    {
        a = NormalizeRoot(a); b = NormalizeRoot(b);
        var left = a.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var right = b.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || left.StartsWith(right, StringComparison.OrdinalIgnoreCase) || right.StartsWith(left, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveActualPath(string path)
    {
        var full = NormalizeRoot(path);
        var cursor = full;
        var suffix = new Stack<string>();
        while (!Directory.Exists(cursor))
        {
            var parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase)) throw new DirectoryNotFoundException($"No existing parent folder for {path}");
            suffix.Push(Path.GetFileName(cursor)); cursor = parent;
        }
        var final = NativePath.GetFinalPath(cursor);
        while (suffix.Count > 0) final = Path.Combine(final, suffix.Pop());
        return NormalizeRoot(final);
    }

    private static bool IsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private void ActivityList_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var text = string.Join(Environment.NewLine, ActivityList.SelectedItems.Cast<LogEntry>().Select(x => x.Path));
            if (text.Length > 0) Clipboard.SetText(text);
            e.Handled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_running)
        {
            var answer = MessageBox.Show("A sync is running. Cancel it and close FileSync?", "Sync in progress", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) { e.Cancel = true; return; }
            _closeWhenStopped = true;
            _cancel?.Cancel();
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private sealed record LogEntry(string Kind, string Path, System.Windows.Media.Brush Color);
}

internal static class NativePath
{
    private const uint FileReadAttributes = 0x80;
    private const uint ShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint VolumeNameDos = 0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, System.Text.StringBuilder path, uint length, uint flags);

    public static string GetFinalPath(string path)
    {
        using var handle = CreateFileW(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"Could not resolve folder path: {path}", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
        var buffer = new System.Text.StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, VolumeNameDos);
        if (length == 0 || length >= buffer.Capacity) throw new IOException($"Could not resolve folder path: {path}", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
        var result = buffer.ToString();
        if (result.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase)) return "\\\\" + result[8..];
        return result.StartsWith("\\\\?\\", StringComparison.OrdinalIgnoreCase) ? result[4..] : result;
    }
}

internal sealed record SyncProgress(double Percent, int Copied, int SourceFileCount, string Status, string Detail, (string Kind, string Path)? Log = null);
internal sealed record SyncResult(int Copied, int Deleted, int Failures, bool Cancelled);

internal static class SyncEngine
{
    private const int BufferSize = 1024 * 1024;
    private const FileAttributes ReparsePoint = FileAttributes.ReparsePoint;

    public static SyncResult Run(string source, string destination, IProgress<SyncProgress> progress, CancellationToken token)
    {
        // Complete scans happen before any destination mutation. An inaccessible tree must never be mistaken for an empty tree.
        var sourceTree = Scan(source, token, true);
        var destinationTree = Directory.Exists(destination) ? Scan(destination, token) : new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(destination);

        var sourceFiles = sourceTree.Values.Count(x => !x.IsDirectory);
        var copyFiles = sourceTree.Values.Where(x => !x.IsDirectory && (!destinationTree.TryGetValue(x.Relative, out var d) || d.IsDirectory)).OrderBy(x => x.Relative, StringComparer.OrdinalIgnoreCase).ToList();
        var deleteFiles = destinationTree.Values.Where(x => !x.IsDirectory && (x.IsLink || !sourceTree.TryGetValue(x.Relative, out var s) || s.IsDirectory)).OrderByDescending(x => Depth(x.Relative)).ToList();
        var removeDirectories = destinationTree.Values.Where(x => x.IsDirectory && (x.IsLink || !sourceTree.TryGetValue(x.Relative, out var s) || !s.IsDirectory)).OrderByDescending(x => Depth(x.Relative)).ToList();
        var createDirectories = sourceTree.Values.Where(x => x.IsDirectory && (!destinationTree.TryGetValue(x.Relative, out var d) || !d.IsDirectory || d.IsLink)).OrderBy(x => Depth(x.Relative)).ToList();
        var total = Math.Max(1, copyFiles.Count + deleteFiles.Count + removeDirectories.Count + createDirectories.Count);
        var done = 0; var copied = 0; var deleted = 0; var failures = 0;

        void Report(string status, string detail, (string Kind, string Path)? log = null) => progress.Report(new SyncProgress(Math.Min(99, done * 100d / total), copied, sourceFiles, status, detail, log));
        try
        {
            foreach (var entry in deleteFiles)
            {
                token.ThrowIfCancellationRequested();
                var path = SafeDestinationPath(destination, entry.Relative);
                try { File.Delete(path); deleted++; Report("Removing destination items…", entry.Relative, ("DELETED", path)); }
                catch (Exception ex) { failures++; Report("Removing destination items…", ex.Message, ("FAILED", $"{path} — {ex.Message}")); }
                done++;
            }

            foreach (var entry in removeDirectories)
            {
                token.ThrowIfCancellationRequested();
                var path = SafeDestinationPath(destination, entry.Relative);
                try { Directory.Delete(path); deleted++; Report("Removing destination folders…", entry.Relative, ("DELETED", path)); }
                catch (Exception ex) { failures++; Report("Removing destination folders…", ex.Message, ("FAILED", $"{path} — {ex.Message}")); }
                done++;
            }

            foreach (var entry in createDirectories)
            {
                token.ThrowIfCancellationRequested();
                try { var path = SafeDestinationPath(destination, entry.Relative); Directory.CreateDirectory(path); }
                catch (Exception ex) { failures++; Report("Creating folders…", ex.Message, ("FAILED", $"{Path.Combine(destination, entry.Relative)} — {ex.Message}")); }
                done++;
            }

            foreach (var entry in copyFiles)
            {
                token.ThrowIfCancellationRequested();
                var sourcePath = Path.Combine(source, entry.Relative);
                var destinationPath = SafeDestinationPath(destination, entry.Relative);
                try
                {
                    EnsureParentDirectories(destination, entry.Relative);
                    CopyCancellable(sourcePath, destinationPath, token);
                    copied++;
                    Report("Copying files…", entry.Relative, ("COPIED", destinationPath));
                }
                catch (OperationCanceledException) { TryDeletePartial(destinationPath); throw; }
                catch (Exception ex) { failures++; Report("Copying files…", ex.Message, ("FAILED", $"{destinationPath} — {ex.Message}")); }
                done++;
            }
            progress.Report(new SyncProgress(100, copied, sourceFiles, failures == 0 ? "Sync complete" : "Finished with errors", $"{copied} of {sourceFiles} source files copied."));
            return new SyncResult(copied, deleted, failures, false);
        }
        catch (OperationCanceledException)
        {
            return new SyncResult(copied, deleted, failures, true);
        }
    }

    private static Dictionary<string, Entry> Scan(string root, CancellationToken token, bool source = false)
    {
        var result = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(); pending.Push("");
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var relativeDir = pending.Pop();
            var fullDir = relativeDir.Length == 0 ? root : Path.Combine(root, relativeDir);
            foreach (var path in Directory.EnumerateFileSystemEntries(fullDir))
            {
                token.ThrowIfCancellationRequested();
                var attrs = File.GetAttributes(path);
                var isDir = (attrs & FileAttributes.Directory) != 0;
                var rel = Path.GetRelativePath(root, path);
                if ((attrs & ReparsePoint) != 0)
                {
                    if (source) throw new IOException($"The source contains a symbolic link or junction: {Path.Combine(root, rel)}. Sync was stopped before changes were made.");
                    if (isDir) result[rel] = new Entry(rel, true, true);
                    else result[rel] = new Entry(rel, false, true);
                    continue;
                }
                result[rel] = new Entry(rel, isDir, false);
                if (isDir) pending.Push(rel);
            }
        }
        return result;
    }

    private static void EnsureParentDirectories(string root, string relative)
    {
        var parent = Path.GetDirectoryName(relative);
        if (string.IsNullOrEmpty(parent)) return;
        var current = root;
        foreach (var segment in parent.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if (File.Exists(current)) File.Delete(current);
            if (Directory.Exists(current) && IsReparse(current)) throw new IOException("Destination contains a link; refusing to follow it.");
            Directory.CreateDirectory(current);
        }
    }

    private static string SafeDestinationPath(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Destination path escaped the selected folder.");
        var current = root;
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (Directory.Exists(current) && IsReparse(current)) throw new IOException("Destination contains a link; refusing to follow it.");
        }
        return full;
    }

    private static bool IsReparse(string path) => (File.GetAttributes(path) & ReparsePoint) != 0;
    private static int Depth(string path) => path.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar);

    private static void CopyCancellable(string source, string destination, CancellationToken token)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan);
        try
        {
            var buffer = new byte[BufferSize];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
            }
            output.Flush(true);
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
            File.SetCreationTimeUtc(destination, File.GetCreationTimeUtc(source));
            File.SetAttributes(destination, File.GetAttributes(source) & ~FileAttributes.ReparsePoint);
        }
        catch { output.Dispose(); TryDeletePartial(destination); throw; }
    }

    private static void TryDeletePartial(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
    private sealed record Entry(string Relative, bool IsDirectory, bool IsLink);
}

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using MessageBox = System.Windows.MessageBox;
using WinForms = System.Windows.Forms;

namespace FolderSyncChecker;

public partial class MainWindow : Window
{
    private CancellationTokenSource? _checkCts;
    private bool _isChecking;
    private readonly DispatcherTimer _statusTimer;
    private DateTimeOffset _scanStartedAt;
    private DateTimeOffset _lastProgressAt;
    private ScanProgress? _latestProgress;

    public ObservableCollection<SideItem> LeftItems { get; } = new();
    public ObservableCollection<SideItem> RightItems { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        _statusTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _statusTimer.Tick += StatusTimer_Tick;
    }

    private void BrowseLeft_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder();
        if (!string.IsNullOrWhiteSpace(path))
            LeftPathTextBox.Text = path;
    }

    private void BrowseRight_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder();
        if (!string.IsNullOrWhiteSpace(path))
            RightPathTextBox.Text = path;
    }

    private void FolderPath_Drag(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (_isChecking || !e.AllowedEffects.HasFlag(DragDropEffects.Copy) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths ||
            !Directory.Exists(paths[0]))
            return;

        e.Effects = DragDropEffects.Copy;
        if (e.RoutedEvent == DragDrop.PreviewDropEvent)
        {
            var input = (System.Windows.Controls.TextBox)sender;
            input.Text = paths[0];
            input.CaretIndex = input.Text.Length;
        }
    }

    private void FolderPath_Changed(object sender, TextChangedEventArgs e)
    {
        LeftItems.Clear();
        RightItems.Clear();
        RecheckButton.Visibility = Visibility.Collapsed;
        StatusTextBlock.Visibility = Visibility.Collapsed;
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        if (_isChecking)
            return;

        var leftRoot = LeftPathTextBox.Text.Trim().Trim('"');
        var rightRoot = RightPathTextBox.Text.Trim().Trim('"');

        if (string.IsNullOrWhiteSpace(leftRoot) || string.IsNullOrWhiteSpace(rightRoot))
        {
            MessageBox.Show("Enter or select both folder paths first.", "FolderSyncChecker",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!Directory.Exists(leftRoot) || !Directory.Exists(rightRoot))
        {
            MessageBox.Show("One (or both) selected folders do not exist.", "FolderSyncChecker",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string[]? pathsToRecheck = null;
        if (sender == RecheckButton)
        {
            // Both lists contain the same relative paths, including missing items.
            pathsToRecheck = LeftItems.Select(item => item.RelativePath)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        else
        {
            LeftItems.Clear();
            RightItems.Clear();
            RecheckButton.Visibility = Visibility.Collapsed;
        }

        _checkCts = new CancellationTokenSource();
        SetCheckingUi(true);

        try
        {
            var progress = new Progress<ScanProgress>(UpdateProgressUi);

            var result = await Task.Run(
                () => BuildComparisonResult(leftRoot, rightRoot, pathsToRecheck, _checkCts.Token, progress),
                _checkCts.Token);

            _checkCts.Token.ThrowIfCancellationRequested();
            ApplyResult(result);
            RecheckButton.Visibility = LeftItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            StatusTextBlock.Text = pathsToRecheck == null
                ? $"Done. {LeftItems.Count} differences listed."
                : $"Rechecked {pathsToRecheck.Length} paths. Remaining differences: {LeftItems.Count}.";
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "Canceled.";
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "Error.";
            MessageBox.Show(ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetCheckingUi(false);
            _checkCts.Dispose();
            _checkCts = null;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _checkCts?.Cancel();
    }

    private void OpenFileLocation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: SideItem item })
            return;

        try
        {
            if (File.Exists(item.FullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\"")
                {
                    UseShellExecute = true
                });
                return;
            }

            if (Directory.Exists(item.FullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.FullPath}\"")
                {
                    UseShellExecute = true
                });
                return;
            }

            var parent = Path.GetDirectoryName(item.FullPath);
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parent}\"")
                {
                    UseShellExecute = true
                });
                return;
            }

            MessageBox.Show("Location does not exist.", "FolderSyncChecker",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CopyAsPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: SideItem item })
            return;

        try
        {
            System.Windows.Clipboard.SetText(item.FullPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private ComparisonResult BuildComparisonResult(
        string leftRoot,
        string rightRoot,
        string[]? pathsToRecheck,
        CancellationToken token,
        IProgress<ScanProgress> progress)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;

        var leftFolders = new HashSet<string>(cmp);
        var rightFolders = new HashSet<string>(cmp);

        var leftFiles = new Dictionary<string, long>(cmp);
        var rightFiles = new Dictionary<string, long>(cmp);

        if (pathsToRecheck == null)
        {
            progress.Report(new ScanProgress("Scanning left folder...", 0, 0));
            ScanTree(leftRoot, leftFolders, leftFiles, token, progress, "left");

            progress.Report(new ScanProgress("Scanning right folder...", 0, 0));
            ScanTree(rightRoot, rightFolders, rightFiles, token, progress, "right");
        }
        else
        {
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < pathsToRecheck.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var rel = pathsToRecheck[i];
                if (i == 0 || timer.ElapsedMilliseconds >= 200)
                {
                    progress.Report(new ScanProgress($"Rechecking {i + 1:N0} of {pathsToRecheck.Length:N0}",
                        0, 0, rel));
                    timer.Restart();
                }

                ReadEntry(leftRoot, rel, leftFolders, leftFiles);
                ReadEntry(rightRoot, rel, rightFolders, rightFiles);
            }
        }

        progress.Report(new ScanProgress("Comparing differences...", 0, 0));

        var leftItems = new List<SideItem>();
        var rightItems = new List<SideItem>();

        foreach (var rel in leftFolders.Union(rightFolders, cmp))
        {
            token.ThrowIfCancellationRequested();

            var inLeft = leftFolders.Contains(rel);
            var inRight = rightFolders.Contains(rel);

            if (inLeft && !inRight)
            {
                leftItems.Add(new SideItem(rel, ItemState.Present, "Folder exists here", BuildFullPath(leftRoot, rel)));
                rightItems.Add(new SideItem(rel, ItemState.Missing, "Folder missing here", BuildFullPath(rightRoot, rel)));
            }
            else if (!inLeft && inRight)
            {
                leftItems.Add(new SideItem(rel, ItemState.Missing, "Folder missing here", BuildFullPath(leftRoot, rel)));
                rightItems.Add(new SideItem(rel, ItemState.Present, "Folder exists here", BuildFullPath(rightRoot, rel)));
            }
        }

        foreach (var rel in leftFiles.Keys.Union(rightFiles.Keys, cmp))
        {
            token.ThrowIfCancellationRequested();

            var hasL = leftFiles.TryGetValue(rel, out var lSize);
            var hasR = rightFiles.TryGetValue(rel, out var rSize);

            if (hasL && !hasR)
            {
                leftItems.Add(new SideItem(rel, ItemState.Present, $"File exists here ({FormatBytes(lSize)})", BuildFullPath(leftRoot, rel)));
                rightItems.Add(new SideItem(rel, ItemState.Missing, "File missing here", BuildFullPath(rightRoot, rel)));
            }
            else if (!hasL && hasR)
            {
                leftItems.Add(new SideItem(rel, ItemState.Missing, "File missing here", BuildFullPath(leftRoot, rel)));
                rightItems.Add(new SideItem(rel, ItemState.Present, $"File exists here ({FormatBytes(rSize)})", BuildFullPath(rightRoot, rel)));
            }
            else if (hasL && hasR && lSize != rSize)
            {
                leftItems.Add(new SideItem(rel, ItemState.SizeMismatch, $"Size: {FormatBytes(lSize)} (left)", BuildFullPath(leftRoot, rel)));
                rightItems.Add(new SideItem(rel, ItemState.SizeMismatch, $"Size: {FormatBytes(rSize)} (right)", BuildFullPath(rightRoot, rel)));
            }
        }

        return new ComparisonResult(leftItems, rightItems);
    }

    private static void ReadEntry(string root, string rel, HashSet<string> folders, Dictionary<string, long> files)
    {
        var entry = new FileInfo(BuildFullPath(root, rel));
        var attributes = entry.Attributes;
        if (attributes == (FileAttributes)(-1)) // The entry no longer exists on this side.
            return;

        if ((attributes & FileAttributes.Directory) == 0)
            files[rel] = entry.Length;
        else if ((attributes & FileAttributes.ReparsePoint) == 0)
            folders.Add(rel);
    }

    private static void ScanTree(
        string root,
        HashSet<string> folders,
        Dictionary<string, long> files,
        CancellationToken token,
        IProgress<ScanProgress> progress,
        string sideLabel)
    {
        var enumerationOptions = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false
        };

        var stack = new Stack<string>();
        stack.Push(root);

        long folderCount = 0;
        long fileCount = 0;
        long skippedReparsePoints = 0;

        var sw = Stopwatch.StartNew();
        long lastReportedMs = 0;

        while (stack.Count > 0)
        {
            token.ThrowIfCancellationRequested();

            var current = stack.Pop();
            ReportScanProgress(progress, sideLabel, folderCount, fileCount, skippedReparsePoints, current, sw, ref lastReportedMs, force: true);

            IEnumerable<DirectoryInfo> subDirs;
            try
            {
                subDirs = new DirectoryInfo(current).EnumerateDirectories("*", enumerationOptions);
            }
            catch
            {
                subDirs = Array.Empty<DirectoryInfo>();
            }

            foreach (var d in subDirs)
            {
                token.ThrowIfCancellationRequested();

                if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skippedReparsePoints++;
                    continue;
                }

                var rel = NormalizeRel(root, d.FullName);
                folders.Add(rel);
                folderCount++;
                stack.Push(d.FullName);
            }

            IEnumerable<FileInfo> currentFiles;
            try
            {
                currentFiles = new DirectoryInfo(current).EnumerateFiles("*", enumerationOptions);
            }
            catch
            {
                currentFiles = Array.Empty<FileInfo>();
            }

            foreach (var file in currentFiles)
            {
                token.ThrowIfCancellationRequested();

                var rel = NormalizeRel(root, file.FullName);
                try
                {
                    files[rel] = file.Length;
                }
                catch
                {
                    files[rel] = -1;
                }

                fileCount++;
            }

            ReportScanProgress(progress, sideLabel, folderCount, fileCount, skippedReparsePoints, current, sw, ref lastReportedMs);
        }

        progress.Report(new ScanProgress(
            $"Scanning {sideLabel}... folders: {folderCount:N0}, files: {fileCount:N0}",
            folderCount,
            fileCount,
            root,
            skippedReparsePoints));
    }

    private static void ReportScanProgress(
        IProgress<ScanProgress> progress,
        string sideLabel,
        long folderCount,
        long fileCount,
        long skippedReparsePoints,
        string currentPath,
        Stopwatch sw,
        ref long lastReportedMs,
        bool force = false)
    {
        if (!force && sw.ElapsedMilliseconds - lastReportedMs < 200)
            return;

        lastReportedMs = sw.ElapsedMilliseconds;
        progress.Report(new ScanProgress(
            $"Scanning {sideLabel}... folders: {folderCount:N0}, files: {fileCount:N0}",
            folderCount,
            fileCount,
            currentPath,
            skippedReparsePoints));
    }

    private void ApplyResult(ComparisonResult result)
    {
        LeftItems.Clear();
        RightItems.Clear();

        foreach (var item in result.Left)
            LeftItems.Add(item);

        foreach (var item in result.Right)
            RightItems.Add(item);
    }

    private void UpdateProgressUi(ScanProgress progress)
    {
        _latestProgress = progress;
        _lastProgressAt = DateTimeOffset.Now;
        RefreshStatusText();
    }

    private void StatusTimer_Tick(object? sender, EventArgs e)
    {
        RefreshStatusText();
    }

    private void RefreshStatusText()
    {
        if (_latestProgress is not { } progress)
            return;

        var now = DateTimeOffset.Now;
        var elapsed = now - _scanStartedAt;
        var sinceProgress = now - _lastProgressAt;

        var text = $"{progress.Message}, elapsed: {elapsed:mm\\:ss}, last update: {sinceProgress:mm\\:ss}";

        if (progress.SkippedReparsePoints > 0)
            text += $", skipped links: {progress.SkippedReparsePoints:N0}";

        if (!string.IsNullOrWhiteSpace(progress.CurrentPath))
            text += $"  [{progress.CurrentPath}]";

        StatusTextBlock.Text = text;
    }

    private void SetCheckingUi(bool isChecking)
    {
        _isChecking = isChecking;

        LeftPathTextBox.IsReadOnly = isChecking;
        RightPathTextBox.IsReadOnly = isChecking;
        BrowseLeftButton.IsEnabled = !isChecking;
        BrowseRightButton.IsEnabled = !isChecking;
        CheckButton.IsEnabled = !isChecking;
        RecheckButton.IsEnabled = !isChecking;
        CancelButton.IsEnabled = isChecking;

        ScanProgressBar.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;
        StatusTextBlock.Visibility = Visibility.Visible;

        if (isChecking)
        {
            _scanStartedAt = DateTimeOffset.Now;
            _lastProgressAt = _scanStartedAt;
            _latestProgress = new ScanProgress("Starting...", 0, 0);
            _statusTimer.Start();
            RefreshStatusText();
        }
        else
        {
            _statusTimer.Stop();
            _latestProgress = null;
        }
    }

    private static string NormalizeRel(string root, string fullPath)
    {
        var rel = Path.GetRelativePath(root, fullPath);
        rel = rel.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return rel == "." ? string.Empty : rel;
    }

    private static string PickFolder()
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            UseDescriptionForTitle = true,
            Description = "Select a folder"
        };

        var result = dlg.ShowDialog();
        return result == WinForms.DialogResult.OK ? dlg.SelectedPath : "";
    }

    private static string BuildFullPath(string root, string relPath)
        => string.IsNullOrEmpty(relPath) ? root : Path.Combine(root, relPath);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "unknown";
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len /= 1024;
        }
        return $"{len:0.##} {sizes[order]}";
    }
}

public enum ItemState
{
    Present,
    Missing,
    SizeMismatch
}

public sealed class SideItem : INotifyPropertyChanged
{
    public string RelativePath { get; }
    public ItemState State { get; }
    public string Details { get; }
    public string FullPath { get; }

    public SideItem(string relativePath, ItemState state, string details, string fullPath)
    {
        RelativePath = relativePath;
        State = state;
        Details = details;
        FullPath = fullPath;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ComparisonResult
{
    public IReadOnlyList<SideItem> Left { get; }
    public IReadOnlyList<SideItem> Right { get; }

    public ComparisonResult(IReadOnlyList<SideItem> left, IReadOnlyList<SideItem> right)
    {
        Left = left;
        Right = right;
    }
}

public readonly record struct ScanProgress(
    string Message,
    long FolderCount,
    long FileCount,
    string? CurrentPath = null,
    long SkippedReparsePoints = 0);

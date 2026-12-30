using System.Runtime.InteropServices;
using DarkUI.Controls;
using PS5PKGTool.Infrastructure;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfUIElement = System.Windows.UIElement;

namespace PS5PKGTool.Forms;

public partial class MainForm
{
    private static readonly string[] SupportedDropExtensions = [".pkg", ".ffpfsc", ".ffpkg", ".exfat"];

    private readonly HashSet<Control> _dropTargets = new(ReferenceEqualityComparer.Instance);
    private WpfUIElement? _wpfDropTarget;
    private bool _isInternalFileDrag;
    private bool _isDropDispatchPending;
    private object? _cachedDragDataObject;
    private bool _cachedDragAccepted;

    private void InitializeDragDrop()
    {
        AttachDropTarget(this);
        // Attach to HostContainer (the permanent DockPanel root) rather than Child (MediaElement),
        // which has zero render size when idle or playing audio.
        AttachWpfDropTarget(mediaFileHost.HostContainer);
    }

    private void ShutdownDragDrop()
    {
        _cachedDragDataObject = null;
        DetachWpfDropTarget();
        foreach (Control control in _dropTargets.ToArray())
            DetachSingleDropTarget(control);
        _dropTargets.Clear();
    }

    private void AttachDropTarget(Control control)
    {
        if (control.IsDisposed) return;

        if (_dropTargets.Add(control))
        {
            if (control is not RichTextBox { EnableAutoDragDrop: true })
                control.AllowDrop = true;

            control.DragEnter += DropTarget_DragEnter;
            control.DragOver += DropTarget_DragOver;
            control.DragLeave += DropTarget_DragLeave;
            control.DragDrop += DropTarget_DragDrop;
            control.ControlAdded += DropTarget_ControlAdded;
            control.ControlRemoved += DropTarget_ControlRemoved;
        }

        foreach (Control child in control.Controls)
            AttachDropTarget(child);
    }

    private void DetachDropTarget(Control control)
    {
        DetachSingleDropTarget(control);
        foreach (Control child in control.Controls)
            DetachDropTarget(child);
    }

    private void DetachSingleDropTarget(Control control)
    {
        if (!_dropTargets.Remove(control)) return;
        control.DragEnter -= DropTarget_DragEnter;
        control.DragOver -= DropTarget_DragOver;
        control.DragLeave -= DropTarget_DragLeave;
        control.DragDrop -= DropTarget_DragDrop;
        control.ControlAdded -= DropTarget_ControlAdded;
        control.ControlRemoved -= DropTarget_ControlRemoved;
    }

    private void AttachWpfDropTarget(WpfUIElement? element)
    {
        DetachWpfDropTarget();
        if (element is null) return;
        _wpfDropTarget = element;
        element.AllowDrop = true;
        element.PreviewDragEnter += WpfDropTarget_PreviewDragEnterOrOver;
        element.PreviewDragOver += WpfDropTarget_PreviewDragEnterOrOver;
        element.PreviewDragLeave += WpfDropTarget_PreviewDragLeave;
        element.PreviewDrop += WpfDropTarget_PreviewDrop;
    }

    private void DetachWpfDropTarget()
    {
        if (_wpfDropTarget is null) return;
        _wpfDropTarget.PreviewDragEnter -= WpfDropTarget_PreviewDragEnterOrOver;
        _wpfDropTarget.PreviewDragOver -= WpfDropTarget_PreviewDragEnterOrOver;
        _wpfDropTarget.PreviewDragLeave -= WpfDropTarget_PreviewDragLeave;
        _wpfDropTarget.PreviewDrop -= WpfDropTarget_PreviewDrop;
        _wpfDropTarget = null;
    }

    private void DropTarget_ControlAdded(object? sender, ControlEventArgs e)
    {
        if (e.Control is not null) AttachDropTarget(e.Control);
    }

    private void DropTarget_ControlRemoved(object? sender, ControlEventArgs e)
    {
        if (e.Control is not null) DetachDropTarget(e.Control);
    }

    private bool CanAcceptDropsNow() =>
        !IsDisposed && !Disposing && Enabled && !_isScanning && !_isFileBusy && !_isInternalFileDrag && !_isDropDispatchPending;

    private void DropTarget_DragEnter(object? sender, DragEventArgs e) => HandleWinFormsDrag(sender, e);

    private void DropTarget_DragOver(object? sender, DragEventArgs e) => HandleWinFormsDrag(sender, e);

    private void DropTarget_DragLeave(object? sender, EventArgs e) => _cachedDragDataObject = null;

    private void HandleWinFormsDrag(object? sender, DragEventArgs e)
    {
        if (e.Data is null || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (sender is TextBoxBase || (sender is DataGridView grid && grid.Parent is DarkDataGridView { AllowUserToDragDropRows: true }))
                return;
            e.Effect = DragDropEffects.None;
            return;
        }

        if (!CanAcceptDropsNow() || (e.AllowedEffect & DragDropEffects.Copy) == 0)
        {
            e.Effect = DragDropEffects.None;
            return;
        }

        bool accepted = HasCachedDropCandidate(e.Data, () => ExtractFileDropPaths(e.Data));
        e.Effect = accepted ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void DropTarget_DragDrop(object? sender, DragEventArgs e)
    {
        _cachedDragDataObject = null;
        if (e.Data is null || !e.Data.GetDataPresent(DataFormats.FileDrop) || !CanAcceptDropsNow()) return;

        string[]? paths = ExtractFileDropPaths(e.Data);
        if (paths is { Length: > 0 }) QueueDroppedPaths(paths);
    }

    private void WpfDropTarget_PreviewDragEnterOrOver(object sender, WpfDragEventArgs e)
    {
        if (!e.Data.GetDataPresent(WpfDataFormats.FileDrop) ||
            !CanAcceptDropsNow() ||
            (e.AllowedEffects & WpfDragDropEffects.Copy) == 0)
        {
            e.Effects = WpfDragDropEffects.None;
            e.Handled = true;
            return;
        }

        bool accepted = HasCachedDropCandidate(e.Data, () => ExtractWpfFileDropPaths(e.Data));
        e.Effects = accepted ? WpfDragDropEffects.Copy : WpfDragDropEffects.None;
        e.Handled = true;
    }

    private void WpfDropTarget_PreviewDragLeave(object sender, WpfDragEventArgs e) => _cachedDragDataObject = null;

    private void WpfDropTarget_PreviewDrop(object sender, WpfDragEventArgs e)
    {
        _cachedDragDataObject = null;
        if (!e.Data.GetDataPresent(WpfDataFormats.FileDrop)) return;
        e.Handled = true;
        if (!CanAcceptDropsNow()) return;

        string[]? paths = ExtractWpfFileDropPaths(e.Data);
        if (paths is { Length: > 0 }) QueueDroppedPaths(paths);
    }

    private bool HasCachedDropCandidate(object dataObject, Func<string[]?> extractPaths)
    {
        if (ReferenceEquals(dataObject, _cachedDragDataObject))
            return _cachedDragAccepted;

        string[]? paths = extractPaths();
        bool accepted = paths is { Length: > 0 } && HasSupportedDropCandidate(paths);
        _cachedDragDataObject = dataObject;
        _cachedDragAccepted = accepted;
        return accepted;
    }

    private static string[]? ExtractFileDropPaths(IDataObject data)
    {
        try { return data.GetData(DataFormats.FileDrop) as string[]; }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException) { return null; }
    }

    private static string[]? ExtractWpfFileDropPaths(System.Windows.IDataObject data)
    {
        try { return data.GetData(WpfDataFormats.FileDrop) as string[]; }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException) { return null; }
    }

    private void QueueDroppedPaths(string[] paths)
    {
        string[] snapshot = [.. paths];
        _isDropDispatchPending = true;
        try
        {
            // Extract paths synchronously in the OLE callback, then defer scanning so Explorer is not blocked.
            BeginInvoke(new Action(() => _ = OpenDroppedPathsAsync(snapshot)));
        }
        catch (InvalidOperationException)
        {
            _isDropDispatchPending = false;
        }
    }

    private async Task OpenDroppedPathsAsync(string[] droppedPaths)
    {
        _isDropDispatchPending = false;
        if (IsDisposed || Disposing || !Enabled || _isScanning || _isFileBusy || _isInternalFileDrag) return;

        try
        {
            var targets = new List<string>();
            var libraryFolders = new List<string>();
            var manualSources = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in droppedPaths)
            {
                if (!TryClassifyDropPath(raw, out string resolved, out bool isLibraryFolder)) continue;
                if (!seen.Add(resolved)) continue;
                targets.Add(resolved);
                if (isLibraryFolder) libraryFolders.Add(resolved);
                else manualSources.Add(resolved);
            }

            if (targets.Count == 0)
            {
                statusLabel.Text = "Dropped item(s) are not supported PS5 folders, dumps, packages, or filesystem images.";
                return;
            }

            Activate();
            Logger.Info($"Dropped {targets.Count:N0} item(s): {string.Join("; ", targets)}");

            foreach (string folder in libraryFolders) RegisterLibraryFolder(folder);
            foreach (string source in manualSources) RegisterManualSource(source);

            await ScanAsync(targets, merge: true);
        }
        catch (Exception ex)
        {
            Logger.Exception("Drag-and-drop", ex);
            if (!IsDisposed && !Disposing)
                statusLabel.Text = "Drop failed: " + ex.Message;
        }
    }

    private bool HasSupportedDropCandidate(string[] paths)
    {
        foreach (string raw in paths)
            if (TryClassifyDropPath(raw, out _, out _))
                return true;
        return false;
    }

    private bool TryClassifyDropPath(string? raw, out string resolved, out bool isLibraryFolder)
    {
        resolved = string.Empty;
        isLibraryFolder = false;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim())); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }

        if (IsInsidePreviewDirectory(full)) return false;

        if (Directory.Exists(full))
        {
            if (File.Exists(Path.Combine(full, "sce_sys", "param.json")))
            {
                resolved = full;
                return true;
            }
            if (Path.GetFileName(full).Equals("sce_sys", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(Path.Combine(full, "param.json")) &&
                Path.GetDirectoryName(full) is { Length: > 0 } parent &&
                !IsInsidePreviewDirectory(parent))
            {
                resolved = Path.TrimEndingDirectorySeparator(parent);
                return true;
            }
            resolved = full;
            isLibraryFolder = true;
            return true;
        }

        if (!File.Exists(full)) return false;

        string ext = Path.GetExtension(full);
        if (SupportedDropExtensions.Any(supported => ext.Equals(supported, StringComparison.OrdinalIgnoreCase)))
        {
            resolved = full;
            return true;
        }

        string name = Path.GetFileName(full);
        if (name.Equals("eboot.bin", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(full) is { Length: > 0 } dumpDir &&
            !IsInsidePreviewDirectory(dumpDir) &&
            File.Exists(Path.Combine(dumpDir, "sce_sys", "param.json")))
        {
            resolved = Path.TrimEndingDirectorySeparator(dumpDir);
            return true;
        }

        if (name.Equals("param.json", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(full) is { Length: > 0 } sceSys &&
            Path.GetFileName(sceSys).Equals("sce_sys", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(sceSys) is { Length: > 0 } dumpRoot &&
            !IsInsidePreviewDirectory(dumpRoot))
        {
            resolved = Path.TrimEndingDirectorySeparator(dumpRoot);
            return true;
        }

        return false;
    }

    private bool IsInsidePreviewDirectory(string path)
    {
        string preview = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_previewDirectory));
        if (path.Equals(preview, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = Path.EndsInDirectorySeparator(preview) ? preview : preview + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

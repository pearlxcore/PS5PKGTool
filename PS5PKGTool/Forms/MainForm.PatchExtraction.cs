using PS5PKGTool.Core.Models;
using PS5PKGTool.Core.Parsers;
using PS5PKGTool.Infrastructure;

namespace PS5PKGTool.Forms;

public partial class MainForm
{
    /// <summary>
    /// Finds or asks for the base debug package a debug patch package references. A patch cannot be
    /// reconstructed without this package. Library matches and a same-folder match are preferred;
    /// the Open dialog is only shown when nothing usable is found.
    /// </summary>
    private string? SelectBasePackageForPatch(Ps5GameInfo patch)
    {
        if (string.IsNullOrWhiteSpace(patch.ContentId) && string.IsNullOrWhiteSpace(patch.TitleId))
        {
            AppDialog.ShowWarning(
                "The patch package has no content ID or title ID, so its base package cannot be identified.",
                "Patch base package");
            return null;
        }

        List<Ps5GameInfo> candidates = _games
            .Where(game => game.SourceKind == Ps5SourceKind.SonyPackage &&
                           game.Package?.Kind == SonyPkgKind.FinalizedDebug &&
                           !string.IsNullOrWhiteSpace(game.RootPath) &&
                           File.Exists(game.RootPath))
            .Where(game => !string.IsNullOrWhiteSpace(patch.ContentId) &&
                           string.Equals(game.ContentId, patch.ContentId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0 && string.IsNullOrWhiteSpace(patch.ContentId))
        {
            candidates = _games
                .Where(game => game.SourceKind == Ps5SourceKind.SonyPackage &&
                               game.Package?.Kind == SonyPkgKind.FinalizedDebug &&
                               !string.IsNullOrWhiteSpace(game.TitleId) &&
                               string.Equals(game.TitleId, patch.TitleId, StringComparison.OrdinalIgnoreCase) &&
                               string.Equals(CategoryOf(game), "Game", StringComparison.OrdinalIgnoreCase))
                .Where(game => File.Exists(game.RootPath))
                .ToList();
        }
        if (candidates.Count > 0)
        {
            string basePath = candidates[0].RootPath;
            Logger.Info($"Using base package for patch extraction: {basePath}");
            return basePath;
        }

        string? sibling = FindBasePackageBesidePatch(patch);
        if (sibling is not null) return sibling;

        using var dialog = new OpenFileDialog
        {
            Title = "Select the base game package for this patch",
            Filter = "Debug base package (*.pkg)|*.pkg|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = Path.GetDirectoryName(patch.RootPath) ?? string.Empty
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return null;

        if (!IsUsableBasePackage(dialog.FileName, patch))
        {
            AppDialog.ShowWarning(
                "That file is not a matching finalized debug base package. Patch extraction needs the base " +
                "package with the same content ID.",
                "Patch base package");
            return null;
        }
        return dialog.FileName;
    }

    private static string? FindBasePackageBesidePatch(Ps5GameInfo patch)
    {
        if (string.IsNullOrWhiteSpace(patch.ContentId)) return null;
        string? folder = Path.GetDirectoryName(patch.RootPath);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return null;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(folder, "*.pkg"); }
        catch (Exception ex) when (IsFfpfscOperationException(ex)) { return null; }
        foreach (string file in files)
        {
            if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(patch.RootPath),
                    StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                SonyPkgSummary summary = new SonyPkgReader().Read(file);
                if (summary.Kind == SonyPkgKind.FinalizedDebug &&
                    string.Equals(summary.ContentId, patch.ContentId, StringComparison.OrdinalIgnoreCase))
                    return file;
            }
            catch (Exception ex) when (IsFfpfscOperationException(ex))
            {
                // Not a readable package; keep looking.
            }
        }
        return null;
    }

    private static bool IsUsableBasePackage(string path, Ps5GameInfo patch)
    {
        try
        {
            SonyPkgSummary summary = new SonyPkgReader().Read(path);
            if (summary.Kind != SonyPkgKind.FinalizedDebug) return false;
            return string.IsNullOrWhiteSpace(patch.ContentId) ||
                   string.Equals(summary.ContentId, patch.ContentId, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (IsFfpfscOperationException(ex))
        {
            return false;
        }
    }
}

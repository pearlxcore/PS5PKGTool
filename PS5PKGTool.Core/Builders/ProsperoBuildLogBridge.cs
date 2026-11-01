using System.Text.RegularExpressions;
using ProsperoPkgTool;

namespace PS5PKGTool.Core.Builders;

/// <summary>
/// Mirrors the engine's "[stage N/5]" log markers into progress reports. ProsperoPkgTool starts a
/// stage by logging it, then reports percentages while the stage runs; without this bridge the UI
/// would keep showing the previous stage (and its 100%) during a long finalize.
/// </summary>
internal static class ProsperoBuildLogBridge
{
    private static readonly Regex StageMarker = new(@"\[stage\s+(\d+)/\d+\]", RegexOptions.Compiled);

    public static Action<string> Wrap(Action<string>? log, IProgress<SonyDebugPackageProgress>? progress) =>
        message =>
        {
            log?.Invoke(message);
            Match match = StageMarker.Match(message);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out int number)) return;
            // LogStage emits "[stage N/5] ... complete" after the stage's 100% report; do not
            // overwrite that with a fresh 0% start report.
            if (message.Contains(" complete", StringComparison.OrdinalIgnoreCase)) return;
            int index = number - 1;
            if (index < 0 || index >= ProsperoBuildStages.Build.Count) return;
            ProsperoBuildStage stage = ProsperoBuildStages.Build[index];
            progress?.Report(new SonyDebugPackageProgress(ProsperoBuildStages.Name(stage), 0, 0, string.Empty));
        };
}

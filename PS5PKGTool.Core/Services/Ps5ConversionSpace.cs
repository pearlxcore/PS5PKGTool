using PS5PKGTool.Ffpfsc;

namespace PS5PKGTool.Core.Services;

/// <summary>
/// Space a conversion needs before it starts. <see cref="TreeBytes"/> is the extracted staging
/// tree (zero when the source is read in place), and <see cref="OutputBytes"/> is the target image
/// upper bound. Both are deliberately conservative; the disk-space check adds its own margin.
/// </summary>
public readonly record struct Ps5ConversionSpaceEstimate(long TreeBytes, long OutputBytes, bool ExtractsTree);

/// <summary>
/// Estimates the temporary and output space a Tools or library conversion will need. The estimate
/// is advisory: if it cannot be produced, the conversion is allowed to start and reports its own
/// error, exactly as before.
/// </summary>
public static class Ps5ConversionSpaceEstimator
{
    private const long MiB = 1024L * 1024;

    public static bool TryEstimate(string source, Ps5ImageConversionTarget target, bool fromPackage,
        out Ps5ConversionSpaceEstimate estimate, out string? error)
    {
        estimate = default;
        error = null;
        try
        {
            if (fromPackage)
            {
                long payload = SonyPackageImageConversion.EstimatePayloadBytes(source);
                estimate = new Ps5ConversionSpaceEstimate(
                    payload + 64 * MiB,
                    payload + payload / 50 + 64 * MiB,
                    ExtractsTree: true);
                return true;
            }

            if (Directory.Exists(source))
            {
                long payload = Ps5DiskSpace.EstimatePayloadBytes(source);
                estimate = new Ps5ConversionSpaceEstimate(
                    0,
                    payload + payload / 50 + 64 * MiB,
                    ExtractsTree: false);
                return true;
            }

            if (!Ps5ImageConversionService.TryEstimateSpace(source, target, out Ps5ImageConversionSpace space,
                    out error))
                return false;

            estimate = new Ps5ConversionSpaceEstimate(space.TreeBytes, space.OutputBytes, space.ExtractsTree);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                       NotSupportedException or PathTooLongException)
        {
            error = ex.Message;
            return false;
        }
    }
}

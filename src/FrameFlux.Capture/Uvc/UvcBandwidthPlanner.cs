using System.Globalization;

namespace FrameFlux.Capture.Uvc;

internal readonly record struct UvcBandwidthRequest(
    int? ExplicitAlternateSetting,
    int? MaximumPacketSizeBytes,
    double? MaximumBandwidthMbps,
    bool AllowFallback);

/// <summary>
/// Selects UVC VideoStreaming isochronous alternate settings strictly according to explicit caller
/// constraints (when provided) or the standard UVC VS_PROBE payload size (when no override is given).
/// </summary>
internal static class UvcBandwidthPlanner
{
    internal static IReadOnlyList<UvcStreamingAlternateSetting> PlanIsochronousAlternateSettings(
        IReadOnlyList<UvcStreamingAlternateSetting> available,
        uint probeMaxPayloadTransferSize,
        UvcBandwidthRequest request)
    {
        var isoch = available
            .Where(static a => a.TransferType == UvcEndpointTransferType.Isochronous && a.BytesPerInterval > 0)
            .OrderBy(static a => a.BytesPerInterval)
            .ThenBy(static a => a.AlternateSetting)
            .ToList();

        if (isoch.Count == 0)
        {
            throw new InvalidOperationException(
                "The UVC VideoStreaming interface does not expose any isochronous alternate settings.");
        }

        UvcStreamingAlternateSetting primary;
        if (request.ExplicitAlternateSetting is { } explicitAlt)
        {
            primary = isoch.FirstOrDefault(a => a.AlternateSetting == explicitAlt)
                ?? throw new InvalidOperationException(
                    $"Requested UVC alternate setting {explicitAlt} is not supported by this device. " +
                    $"Available: {FormatAvailableList(isoch)}.");
        }
        else if (request.MaximumPacketSizeBytes.HasValue || request.MaximumBandwidthMbps.HasValue)
        {
            var capped = isoch.Where(a =>
                (!request.MaximumPacketSizeBytes.HasValue || a.BytesPerInterval <= request.MaximumPacketSizeBytes.Value) &&
                (!request.MaximumBandwidthMbps.HasValue || a.BandwidthMbps <= request.MaximumBandwidthMbps.Value + 0.001d))
                .ToList();

            if (capped.Count == 0)
            {
                var lowest = isoch[0];
                throw new InvalidOperationException(
                    $"No UVC alternate setting fits within the requested bandwidth cap " +
                    $"(maxPacketSize={request.MaximumPacketSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "none"}, " +
                    $"maxBandwidthMbps={request.MaximumBandwidthMbps?.ToString("0.###", CultureInfo.InvariantCulture) ?? "none"}). " +
                    $"Minimum supported tier is Alt {lowest.AlternateSetting} ({lowest.BytesPerInterval} B/uFrame, {lowest.BandwidthMbps:0.###} Mbps).");
            }

            // Pick the highest-throughput tier that still respects the caller's cap.
            primary = capped[^1];
        }
        else
        {
            // Standard UVC behavior: pick the smallest alternate setting that satisfies the device's
            // reported dwMaxPayloadTransferSize (or the largest available if firmware exceeds all tiers).
            primary = isoch.FirstOrDefault(a => a.BytesPerInterval >= probeMaxPayloadTransferSize)
                ?? isoch[^1];
        }

        if (!request.AllowFallback)
        {
            return [primary];
        }

        var plan = new List<UvcStreamingAlternateSetting> { primary };
        for (var i = isoch.Count - 1; i >= 0; i--)
        {
            var candidate = isoch[i];
            if (candidate.AlternateSetting != primary.AlternateSetting &&
                candidate.BytesPerInterval < primary.BytesPerInterval)
            {
                plan.Add(candidate);
            }
        }

        return plan;
    }

    internal static bool HasExplicitBandwidthOverride(UvcBandwidthRequest request) =>
        request.ExplicitAlternateSetting.HasValue ||
        request.MaximumPacketSizeBytes.HasValue ||
        request.MaximumBandwidthMbps.HasValue;

    private static string FormatAvailableList(IReadOnlyList<UvcStreamingAlternateSetting> settings) =>
        string.Join(
            ", ",
            settings.Select(static a =>
                $"Alt {a.AlternateSetting} ({a.BytesPerInterval}B, {a.BandwidthMbps.ToString("0.#", CultureInfo.InvariantCulture)}Mbps)"));
}

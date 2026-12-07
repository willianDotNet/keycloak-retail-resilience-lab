using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace ProtectedCatalog.Api.Observability;

/// <summary>
/// Collects measurements from <see cref="Telemetry.Meter"/> via <see cref="MeterListener"/>
/// and renders Prometheus text exposition format on /metrics without relying on pre-release packages.
/// </summary>
public sealed class PrometheusMetricsRegistry : IDisposable
{
    private static readonly double[] HistogramBucketsMs = [5, 10, 25, 50, 100, 250, 500, 1000, 2500];

    private readonly MeterListener _listener;
    private readonly ConcurrentDictionary<string, InstrumentMetadata> _metadata = new();
    private readonly ConcurrentDictionary<SeriesKey, long> _counters = new();
    private readonly ConcurrentDictionary<SeriesKey, HistogramAccumulator> _histograms = new();
    private readonly Func<int>? _jwksStaleGaugeProvider;

    public PrometheusMetricsRegistry(Func<int>? jwksStaleGaugeProvider = null)
    {
        _jwksStaleGaugeProvider = jwksStaleGaugeProvider;
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == Telemetry.MeterName)
                {
                    var metricType = instrument switch
                    {
                        Counter<long> => "counter",
                        Histogram<double> => "histogram",
                        _ => "gauge"
                    };
                    _metadata[instrument.Name] = new InstrumentMetadata(
                        instrument.Name,
                        instrument.Description ?? string.Empty,
                        metricType);
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };

        _listener.SetMeasurementEventCallback<long>(OnLongMeasurement);
        _listener.SetMeasurementEventCallback<double>(OnDoubleMeasurement);
        _listener.Start();
    }

    private void OnLongMeasurement(
        Instrument instrument,
        long measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        var key = BuildSeriesKey(instrument.Name, tags);
        _counters.AddOrUpdate(key, measurement, (_, existing) => existing + measurement);
    }

    private void OnDoubleMeasurement(
        Instrument instrument,
        double measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        var key = BuildSeriesKey(instrument.Name, tags);
        var acc = _histograms.GetOrAdd(key, _ => new HistogramAccumulator(HistogramBucketsMs.Length));
        acc.Observe(measurement, HistogramBucketsMs);
    }

    public string RenderPrometheusText()
    {
        var sb = new StringBuilder();

        foreach (var meta in _metadata.Values.OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            sb.Append("# HELP ").Append(meta.Name).Append(' ').AppendLine(meta.Description);
            sb.Append("# TYPE ").Append(meta.Name).Append(' ').AppendLine(meta.Type);

            if (meta.Type == "counter")
            {
                var matching = _counters
                    .Where(kv => kv.Key.MetricName == meta.Name)
                    .OrderBy(kv => kv.Key.FormattedLabels, StringComparer.Ordinal);

                foreach (var entry in matching)
                {
                    sb.Append(meta.Name);
                    if (!string.IsNullOrEmpty(entry.Key.FormattedLabels))
                    {
                        sb.Append('{').Append(entry.Key.FormattedLabels).Append('}');
                    }
                    sb.Append(' ').Append(entry.Value.ToString(CultureInfo.InvariantCulture)).AppendLine();
                }
            }
            else if (meta.Type == "histogram")
            {
                var matching = _histograms
                    .Where(kv => kv.Key.MetricName == meta.Name)
                    .OrderBy(kv => kv.Key.FormattedLabels, StringComparer.Ordinal);

                foreach (var entry in matching)
                {
                    var snapshot = entry.Value.Snapshot();
                    var baseLabels = entry.Key.FormattedLabels;

                    for (var i = 0; i < HistogramBucketsMs.Length; i++)
                    {
                        var le = HistogramBucketsMs[i].ToString(CultureInfo.InvariantCulture);
                        AppendBucketLine(sb, meta.Name, baseLabels, le, snapshot.Buckets[i]);
                    }
                    AppendBucketLine(sb, meta.Name, baseLabels, "+Inf", snapshot.Count);

                    sb.Append(meta.Name).Append("_sum");
                    if (!string.IsNullOrEmpty(baseLabels))
                    {
                        sb.Append('{').Append(baseLabels).Append('}');
                    }
                    sb.Append(' ').Append(snapshot.Sum.ToString("0.###", CultureInfo.InvariantCulture)).AppendLine();

                    sb.Append(meta.Name).Append("_count");
                    if (!string.IsNullOrEmpty(baseLabels))
                    {
                        sb.Append('{').Append(baseLabels).Append('}');
                    }
                    sb.Append(' ').Append(snapshot.Count.ToString(CultureInfo.InvariantCulture)).AppendLine();
                }
            }
        }

        var staleActive = _jwksStaleGaugeProvider?.Invoke() ?? 0;
        sb.AppendLine("# HELP catalog_jwks_stale_grace_active Indicates 1 when ProtectedCatalog.Api is serving JWTs using stale JWKS grace cache during IdP outage");
        sb.AppendLine("# TYPE catalog_jwks_stale_grace_active gauge");
        sb.Append("catalog_jwks_stale_grace_active ").Append(staleActive.ToString(CultureInfo.InvariantCulture)).AppendLine();

        return sb.ToString();
    }

    private static void AppendBucketLine(
        StringBuilder sb,
        string metricName,
        string baseLabels,
        string le,
        long cumulativeCount)
    {
        sb.Append(metricName).Append("_bucket{");
        if (!string.IsNullOrEmpty(baseLabels))
        {
            sb.Append(baseLabels).Append(',');
        }
        sb.Append("le=\"").Append(le).Append("\"} ")
            .Append(cumulativeCount.ToString(CultureInfo.InvariantCulture))
            .AppendLine();
    }

    private static SeriesKey BuildSeriesKey(string metricName, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.IsEmpty)
        {
            return new SeriesKey(metricName, string.Empty);
        }

        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            sorted[tag.Key] = Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        var sb = new StringBuilder();
        var first = true;
        foreach (var kv in sorted)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(kv.Key).Append("=\"").Append(EscapeLabelValue(kv.Value)).Append('"');
        }

        return new SeriesKey(metricName, sb.ToString());
    }

    private static string EscapeLabelValue(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal);

    public void Dispose() => _listener.Dispose();

    private sealed record InstrumentMetadata(string Name, string Description, string Type);
    private readonly record struct SeriesKey(string MetricName, string FormattedLabels);

    private sealed class HistogramAccumulator
    {
        private readonly object _lock = new();
        private readonly long[] _bucketCounts;
        private double _sum;
        private long _count;

        public HistogramAccumulator(int bucketCount) => _bucketCounts = new long[bucketCount];

        public void Observe(double value, double[] bounds)
        {
            lock (_lock)
            {
                _sum += value;
                _count++;
                for (var i = 0; i < bounds.Length; i++)
                {
                    if (value <= bounds[i])
                    {
                        _bucketCounts[i]++;
                    }
                }
            }
        }

        public (long[] Buckets, double Sum, long Count) Snapshot()
        {
            lock (_lock)
            {
                return ((long[])_bucketCounts.Clone(), _sum, _count);
            }
        }
    }
}

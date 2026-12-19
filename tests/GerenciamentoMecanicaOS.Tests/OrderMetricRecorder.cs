using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanicaOS.Infrastructure.Observability;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace GerenciamentoMecanicaOS.Tests;

internal sealed record OrderMetricSample(string Name, double Value, Dictionary<string, object?> Tags);

internal sealed class OrderMetricRecorder : IDisposable
{
    private readonly MeterListener listener = new();
    internal ConcurrentQueue<OrderMetricSample> Samples { get; } = new();
    internal Action<OrderMetricSample>? AfterMeasurement { get; set; }
    internal OrderMetricRecorder(bool durations = true)
    {
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == OrderBusinessTelemetry.MeterName && (durations || !instrument.Name.EndsWith(".duration")))
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            Add(new(instrument.Name, value, tags.ToArray().ToDictionary())));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            Add(new(instrument.Name, value, tags.ToArray().ToDictionary())));
        listener.Start();
    }
    private void Add(OrderMetricSample sample) { Samples.Enqueue(sample); AfterMeasurement?.Invoke(sample); }
    internal IEnumerable<OrderMetricSample> Named(string name) => Samples.Where(sample => sample.Name == "mecanica.orders." + name);
    public void Dispose() => listener.Dispose();
}

internal sealed record OrderTransitionSpan(string TraceId, string SpanId, string ParentSpanId, string Name,
    string Status, Dictionary<string, object?> Tags);

internal sealed class OrderTransitionRecording : IDisposable
{
    internal List<OrderTransitionSpan> Spans { get; } = [];
    private readonly TracerProvider provider;
    internal OrderTransitionRecording() => provider = Sdk.CreateTracerProviderBuilder()
        .AddSource(OrderBusinessTelemetry.MeterName).SetSampler(new AlwaysOnSampler())
        .AddProcessor(new SafeTraceProcessor()).AddProcessor(new SimpleActivityExportProcessor(new Exporter(Spans))).Build();
    public void Dispose() => provider.Dispose();
    private sealed class Exporter(List<OrderTransitionSpan> spans) : BaseExporter<Activity>
    {
        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var activity in batch)
                spans.Add(new(activity.TraceId.ToHexString(), activity.SpanId.ToHexString(), activity.ParentSpanId.ToHexString(),
                    activity.DisplayName, activity.Status.ToString(), activity.TagObjects.ToDictionary()));
            return ExportResult.Success;
        }
    }
}

internal static class OrderMetricEvidence
{
    internal static void Write(string name, object observed)
    {
        var folder = Environment.GetEnvironmentVariable("ORDER_TELEMETRY_EVIDENCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(folder)) return;
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(observed,
            new JsonSerializerOptions { WriteIndented = true }));
    }
}

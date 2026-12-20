using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using GerenciamentoMecanica.Observability;

namespace GerenciamentoMecanica.TelemetryTests;

public sealed partial class ServiceTelemetryTests
{
    [Test]
    public async Task OperationalSignalsReachAllThreeOtlpPipelinesWithoutMetricCaseIdentifiers()
    {
        await using var collector = new HttpEndpoint();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(Settings(collector.Url));
        builder.AddServiceObservability(Service);
        await using var app = builder.Build();
        var traces = app.Services.GetRequiredService<TracerProvider>();
        var metrics = app.Services.GetRequiredService<MeterProvider>();
        var logs = app.Services.GetRequiredService<LoggerProvider>();
        var order = Guid.NewGuid(); var message = Guid.NewGuid();
        OperationSignals.Record("outbox.publish", "failed", "FAILED", 5, order, message,
            logger: app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OperationalSignals"));
        traces.ForceFlush(3000); metrics.ForceFlush(3000); logs.ForceFlush(3000);
        foreach (var signal in new[] { "traces", "metrics", "logs" })
        {
            var data = string.Join("", collector.Requests.Where(x => x.Path == "/v1/" + signal).Select(x => Encoding.UTF8.GetString(x.Body)));
            Assert.That(data, Does.Contain("outbox.publish").And.Contain("FAILED").And.Contain("operational_state"), signal);
            Assert.That(data, Does.Not.Contain(Private));
            if (signal == "metrics")
            {
                Assert.That(data, Does.Contain(OperationSignals.TerminalFailures));
                Assert.That(data, Does.Not.Contain(order.ToString()).And.Not.Contain(message.ToString()));
            }
            else Assert.That(data, Does.Contain(order.ToString()).And.Contain(message.ToString()));
        }
        Assert.That(collector.Requests.All(x => x.ApiKey is null), Is.True);
    }
}

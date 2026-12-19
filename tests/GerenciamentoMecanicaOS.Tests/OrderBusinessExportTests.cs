using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure.Observability;
using GerenciamentoMecanicaOS.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace GerenciamentoMecanica.TelemetryTests;

public sealed partial class ServiceTelemetryTests
{
    [Test]
    public async Task Business_signals_export_closed_dimensions_and_correlated_sanitized_logs_and_traces()
    {
        await using var collector = new HttpEndpoint();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(Settings(collector.Url));
        builder.AddServiceObservability("mecanica-os");
        builder.Services.AddMetrics().AddSingleton<OrderBusinessTelemetry>();
        await using var app = builder.Build();
        await app.StartAsync();
        try
        {
            var metrics = app.Services.GetRequiredService<OrderBusinessTelemetry>();
            var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
            var committed = new CommittedOrderTransition(Guid.NewGuid(), Guid.NewGuid(), 7,
                new(OrderStatus.InExecution, OrderStatus.WaitingForPayment, "ServiceCompleted"), now, 2, Guid.NewGuid(), Guid.NewGuid());
            using (var span = OrderBusinessTelemetry.StartTransition(committed))
            {
                Assert.That(span, Is.Not.Null);
                span!.SetTag("message.body", Private);
                span.SetTag("email", Private);
                span.SetBaggage("secret", Private);
                span.TraceStateString = "private=" + Private;
                metrics.RecordCommitted(committed);
                metrics.RecordDurations(committed, [new(1, "Received", now.AddSeconds(-63), "OrderCreated"),
                    new(6, "InExecution", now.AddSeconds(-20), "ExecutionStarted"), new(7, "WaitingForPayment", now, "ServiceCompleted")]);
                app.Services.GetRequiredService<ILogger<ServiceTelemetryTests>>().LogInformation(new EventId(2050),
                    "Transição {transition_id}, OS {order_id}, sequência {sequence}, de {previous_status} para {new_status}, motivo {reason}, em {occurred_at}, campo privado {document}.",
                    committed.Id, committed.OrderId, committed.Sequence, "InExecution", "WaitingForPayment", "ServiceCompleted", now, Private);
                // A caller cannot preserve arbitrary values in the newly allowed structured fields.
                app.Services.GetRequiredService<ILogger<ServiceTelemetryTests>>().LogInformation(
                    "Campos inválidos: {reason}, {new_status}, {stage}, {outcome}, {occurred_at}", Private, Private, Private, Private, Private);
            }
            var meter = app.Services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>().Create(OrderBusinessTelemetry.MeterName);
            meter.CreateCounter<long>("mecanica.orders.synthetic").Add(1,
                new("stage", "execution"), new("order_id", committed.OrderId.ToString()), new("document", Private));
            app.Services.GetRequiredService<TracerProvider>().ForceFlush(3000);
            app.Services.GetRequiredService<MeterProvider>().ForceFlush(3000);
            app.Services.GetRequiredService<LoggerProvider>().ForceFlush(3000);
            var requests = collector.Requests.ToArray();
            string Signal(string path) => string.Join("", requests.Where(row => row.Path == "/v1/" + path).Select(row => Encoding.UTF8.GetString(row.Body)));
            var metricBody = Signal("metrics");
            var traceBody = Signal("traces");
            var logBody = Signal("logs");
            Assert.That(requests.Select(row => row.Path).Distinct(), Is.EquivalentTo(new[] { "/v1/traces", "/v1/logs", "/v1/metrics" }));
            Assert.That(metricBody, Does.Contain("mecanica.orders.transitions").And.Contain("mecanica.orders.stage.duration").And.Contain("mecanica.orders.service.duration"));
            Assert.That(metricBody, Does.Contain("stage").And.Contain("execution").And.Contain("outcome").And.Contain("completed"));
            Assert.That(metricBody, Does.Not.Contain(committed.OrderId.ToString()).And.Not.Contain("order_id").And.Not.Contain("document"));
            Assert.That(traceBody, Does.Contain("order transition").And.Contain(committed.OrderId.ToString()).And.Contain("ServiceCompleted"));
            Assert.That(logBody, Does.Contain(committed.OrderId.ToString()).And.Contain("ServiceCompleted").And.Contain("occurred_at"));
            foreach (var body in new[] { metricBody, traceBody, logBody })
            {
                Assert.That(body, Does.Not.Contain(Private));
                Assert.That(body, Does.Contain("mecanica-os").And.Contain("deployment.environment.name").And.Contain("hom"));
            }
            Assert.That(requests.All(row => row.ApiKey is null), Is.True);
            OrderMetricEvidence.Write("otel-loopback", new { receiver = "local OTLP HTTP/protobuf", service = "mecanica-os",
                environment = "hom", observed_signals = requests.Select(row => row.Path).Distinct().ToArray(),
                business_ids_only_in_logs_and_traces = true, private_marker_absent = true,
                stage_duration_instrument = "mecanica.orders.stage.duration", order_id = committed.OrderId });
        }
        finally { await app.StopAsync(); }
    }
}

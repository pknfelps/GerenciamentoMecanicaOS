using System.Diagnostics;
using Dapper;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.OutboxTesting;
using GerenciamentoMecanicaOS.Infrastructure.Messaging;
using Npgsql;

namespace GerenciamentoMecanicaOS.Tests;

public sealed partial class OutboxPublisherTests
{
    [Test]
    public async Task OriginalTraceSurvivesFiveFailuresAndResumeWithDistinctProducerSpans()
    {
        string original;
        using (var creation = new Activity("original-event").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            creation.TraceStateString = "secret=DO_NOT_PROPAGATE";
            creation.AddBaggage("secret", "DO_NOT_PROPAGATE");
            await SeedAsync();
            original = (await ReadAsync()).TraceParent;
            Assert.That(original, Is.EqualTo(creation.Id));
        }
        var parent = OutboxTelemetry.Read(original);
        using var recorder = new AttemptRecording();
        using var sqs = new ControlledSqsClient();
        using var worker = new Activity("unrelated-worker").SetIdFormat(ActivityIdFormat.W3C).Start();
        var body = (await ReadAsync()).Payload;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.That(await Publisher(sqs).PublishNextAsync(default), Is.True);
            Assert.That((await ReadAsync()).TraceParent, Is.EqualTo(original));
            if (attempt < 5) clock.Advance(TimeSpan.FromSeconds(1 << (attempt - 1)));
        }
        Assert.That(await OutboxPublisher.ResumeAsync(dataSource, messageId, clock, default), Is.True);
        sqs.Send = _ => Task.FromResult(new Amazon.SQS.Model.SendMessageResponse { MessageId = "acknowledged" });
        Assert.That(await Publisher(sqs).PublishNextAsync(default), Is.True);
        Assert.That((await ReadAsync()).TraceParent, Is.EqualTo(original));
        Assert.That(sqs.TraceParents, Has.Count.EqualTo(6).And.All.EqualTo(original));
        Assert.That(sqs.Bodies, Has.Count.EqualTo(6).And.All.EqualTo(body));
        Assert.That(body, Does.Not.Contain("traceparent").And.Not.Contain("tracestate").And.Not.Contain("baggage"));
        Assert.That(recorder.Spans, Has.Count.EqualTo(6));
        Assert.That(recorder.Spans.Select(span => span.SpanId).Distinct().Count(), Is.EqualTo(6));
        Assert.That(recorder.Spans.Select(span => span.TraceId), Is.All.EqualTo(parent.TraceId.ToHexString()));
        Assert.That(recorder.Spans.Select(span => span.ParentSpanId), Is.All.EqualTo(parent.SpanId.ToHexString()));
        Assert.That(recorder.Spans.Take(5).Select(span => span.Status), Is.All.EqualTo(ActivityStatusCode.Error.ToString()));
        Assert.That(recorder.Spans.Last().Status, Is.EqualTo(ActivityStatusCode.Ok.ToString()));
        Assert.That(recorder.Spans.Select(span => span.Tags["messaging.operation.attempt"]), Is.EqualTo(new object[] { 1, 2, 3, 4, 5, 1 }));
        TraceEvidence.Write("retry-resume", new { message_id = messageId, traceparent = original, attempts = recorder.Spans });
    }
}

using GerenciamentoMecanica.Observability;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Dapper;
using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Domain;
using Npgsql;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Infrastructure.Messaging;

public sealed record OutboxDestinations(IReadOnlyDictionary<string, string> QueueNames);

public sealed class OutboxPublisher(NpgsqlDataSource dataSource, IAmazonSQS sqs, OutboxDestinations destinations,
    TimeProvider clock, ILogger<OutboxPublisher> logger, IAttendance? attendance = null)
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    public async Task<bool> PublishNextAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var message = await connection.QuerySingleOrDefaultAsync<Row>(new CommandDefinition("""
            SELECT message_id AS "Id", order_id AS "OrderId", message_type AS "Type", payload::text AS "Body", attempt_count AS "AttemptCount", trace_parent AS "TraceParent"
            FROM order_outbox WHERE status = 'PENDING' AND next_attempt_at <= @Now
            ORDER BY next_attempt_at, created_at, message_id
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """, new { Now = clock.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));
        if (message is null)
            return false;

        using var activity = OutboxTelemetry.StartAttempt(message.TraceParent, message.Id, message.OrderId, message.AttemptCount + 1);
        try
        {
            // Keep the lock until the bounded send and state update complete so concurrent workers skip this row.
            string? error = null;
            if (message.Type == "SendEmail")
            {
                try
                {
                    var prepared = await OperationalEmail.PrepareAsync(message.Id, message.OrderId, message.Body,
                        attendance, cancellationToken);
                    var stored = await connection.QuerySingleAsync<string>(new CommandDefinition("""
                        UPDATE order_outbox SET payload = CAST(@Body AS jsonb) WHERE message_id = @Id
                        RETURNING payload::text
                        """, new { message.Id, Body = prepared }, transaction, cancellationToken: cancellationToken));
                    message = message with { Body = stored };
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                    exception is OrderFailure or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
                {
                    error = "DestinatarioOperacionalIndisponivel";
                }
            }
            error ??= await SendAsync(message, cancellationToken);
            var attempts = message.AttemptCount + 1;
            var now = clock.GetUtcNow().UtcDateTime;
            var status = error is null ? "PUBLISHED" : attempts >= MaxAttempts ? "FAILED" : "PENDING";
            var nextAttempt = status == "PENDING" ? now.AddSeconds(1 << (attempts - 1)) : now;
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE order_outbox
                SET status = @Status, attempt_count = @Attempts, next_attempt_at = @NextAttempt,
                    published_at = @PublishedAt, last_error = @Error
                WHERE message_id = @Id
                """, new
            {
                message.Id, Status = status, Attempts = attempts, NextAttempt = nextAttempt,
                PublishedAt = error is null ? now : (DateTime?)null, Error = error
            }, transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);

            OperationSignals.Outbox(status, attempts, message.OrderId, message.Id, logger);
            var level = error is null ? LogLevel.Information : LogLevel.Warning;
            logger.Log(level,
                "Publicação SQS {outcome}. OS {order_id}, evento {message_type}, mensagem {message_id}, tentativa {attempt}, código {error_code}.",
                status, message.OrderId, message.Type, message.Id, attempts, error);
            OutboxTelemetry.Finish(activity, error is null);
            return true;
        }
        catch
        {
            OutboxTelemetry.Finish(activity, accepted: false);
            throw;
        }
    }

    public static async Task<bool> ResumeAsync(NpgsqlDataSource dataSource, Guid messageId, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE order_outbox
            SET status = 'PENDING', attempt_count = 0, next_attempt_at = @Now, last_error = NULL
            WHERE message_id = @MessageId AND status = 'FAILED'
            """, new { MessageId = messageId, Now = clock.GetUtcNow().UtcDateTime }, cancellationToken: cancellationToken));
        if (updated == 1) OperationSignals.Record("outbox.publish", "resumed", "PENDING", messageId: messageId);
        return updated == 1;
    }

    private async Task<string?> SendAsync(Row message, CancellationToken cancellationToken)
    {
        if (!destinations.QueueNames.TryGetValue(message.Type, out var name))
            return "DestinoSqsNaoConfigurado";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SendTimeout);
        try
        {
            var destination = await sqs.GetQueueUrlAsync(new GetQueueUrlRequest { QueueName = name }, timeout.Token);
            if (string.IsNullOrWhiteSpace(destination.QueueUrl))
                return "SqsSemUrlDeDestino";
            var response = await sqs.SendMessageAsync(new SendMessageRequest
            {
                QueueUrl = destination.QueueUrl,
                MessageBody = message.Body,
                MessageAttributes = new() { ["traceparent"] = new MessageAttributeValue { DataType = "String", StringValue = message.TraceParent } }
            }, timeout.Token);
            return string.IsNullOrWhiteSpace(response.MessageId) ? "SqsSemConfirmacao" : null;
        }
        catch (AmazonServiceException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return string.IsNullOrWhiteSpace(exception.ErrorCode) ? exception.GetType().Name : exception.ErrorCode;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is OperationCanceledException or AmazonClientException or HttpRequestException)
        {
            return exception is OperationCanceledException ? "SqsTimeout" : exception.GetType().Name;
        }
    }

    private sealed record Row(Guid Id, Guid OrderId, string Type, string Body, int AttemptCount, string TraceParent);
}

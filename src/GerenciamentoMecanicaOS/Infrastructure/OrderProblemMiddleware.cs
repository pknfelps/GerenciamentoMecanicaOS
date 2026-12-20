using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanica.Observability;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace GerenciamentoMecanicaOS.Infrastructure;

public sealed class OrderProblemMiddleware(RequestDelegate next, ILogger<OrderProblemMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (OrderFailure failure) when (!context.Response.HasStarted)
        {
            var status = failure.Kind switch
            {
                OrderFailureKind.Invalid => 400,
                OrderFailureKind.NotFound => 404,
                OrderFailureKind.Forbidden => 403,
                OrderFailureKind.Conflict => 409,
                OrderFailureKind.Rule => 422,
                OrderFailureKind.Unavailable => 503,
                OrderFailureKind.Timeout => 504,
                _ => 500
            };
            if (status >= 500) OperationSignals.Record("order.request", "technical_failure", logger: logger);
            await WriteAsync(context, status, failure.Message, failure.Code);
        }
        catch (NpgsqlException error) when (!context.Response.HasStarted)
        {
            OperationSignals.Record("order.request", "technical_failure", logger: logger);
            logger.LogError("Falha no PostgreSQL de OS. ExceptionType: {ExceptionType}. RequestId: {RequestId}",
                error.GetType().FullName, context.TraceIdentifier);
            await WriteAsync(context, 503, "Persistência de ordens temporariamente indisponível.", null);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted)
                context.Response.StatusCode = 499;
        }
        catch (Exception error) when (!context.Response.HasStarted)
        {
            OperationSignals.Record("order.request", "technical_failure", logger: logger);
            logger.LogError("Falha durante o processamento da ordem. ExceptionType: {ExceptionType}. RequestId: {RequestId}",
                error.GetType().FullName, context.TraceIdentifier);
            await WriteAsync(context, 500, "Ocorreu um erro inesperado ao processar a ordem.", null);
        }
    }

    private static async Task WriteAsync(HttpContext context, int status, string detail, string? code)
    {
        context.Response.Clear();
        context.Response.StatusCode = status;
        var problem = new ProblemDetails { Status = status, Detail = detail, Instance = context.Request.Path };
        if (code is not null)
            problem.Extensions["code"] = code;
        await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json",
            cancellationToken: context.RequestAborted);
    }
}

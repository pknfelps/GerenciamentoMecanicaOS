using System.Text.Json.Nodes;
using GerenciamentoMecanicaOS.Compositor.Reads;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace GerenciamentoMecanicaOS.Compositor;

internal static class OrderOpenApi
{
    internal const string DetailsOperation = "GetOrderDetails";

    internal static void Configure(OpenApiOptions options)
    {
        options.AddSchemaTransformer((schema, context, _) =>
        {
            if (context.JsonTypeInfo.Type == typeof(CompositionIssue) &&
                schema.Properties?["code"] is OpenApiSchema code)
            {
                code.Enum =
                [
                    JsonValue.Create(OrderComposition.DataMissing),
                    JsonValue.Create(OrderComposition.NotGenerated),
                    JsonValue.Create(OrderComposition.DependencyUnavailable)
                ];
                code.Description = "DATA_MISSING indica dado ausente. NOT_GENERATED indica informação ainda não gerada. " +
                    "DEPENDENCY_UNAVAILABLE indica falha ou inconsistência na consulta de uma dependência.";
            }
            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, _, _) =>
        {
            if (operation.OperationId == DetailsOperation)
            {
                ((OpenApiResponse)operation.Responses!["200"]).Description =
                    "OS encontrada. partial é true quando houve falha ou inconsistência em dados complementares. " +
                    "Blocos sem dados são nulos e issues detalha o motivo.";
                ((OpenApiResponse)operation.Responses["404"]).Description = "OS inexistente.";
                ((OpenApiResponse)operation.Responses["503"]).Description = "O serviço de OS não pôde responder à consulta principal.";
            }
            return Task.CompletedTask;
        });
    }
}

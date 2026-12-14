using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Domain;
using System.Net.Mail;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Infrastructure.Messaging;

internal static class OperationalEmail
{
    public static async Task<string> PrepareAsync(Guid messageId, Guid orderId, string body,
        IAttendance? attendance, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        // A bounded send may have succeeded before the producer could confirm it. Reuse its snapshot.
        if (root.TryGetProperty("email", out _))
            return body;

        if (attendance is null)
            throw new OrderFailure(OrderFailureKind.Unavailable, "Atendimento não configurado.");

        var customerId = root.GetProperty("customer_id").GetGuid();
        var status = Enum.Parse<OrderStatus>(root.GetProperty("status").GetString()!);
        var customer = await attendance.GetCustomerAsync(customerId, cancellationToken);
        if (customer?.Id != customerId || string.IsNullOrWhiteSpace(customer.Name) || string.IsNullOrWhiteSpace(customer.Email) ||
            !SafeHeader(customer.Name, 100) || !SafeHeader(customer.Email, 254) ||
            !MailAddress.TryCreate(customer.Email, out var mailbox) || mailbox.Address != customer.Email ||
            mailbox.DisplayName.Length != 0)
            throw new OrderFailure(OrderFailureKind.Unavailable, "Destinatário operacional indisponível.");

        var budget = status == OrderStatus.WaitingForApproval;
        var text = budget
            ? $"O orçamento da ordem de serviço {orderId:D} está disponível. Consulte o sistema para aprovar, recusar ou solicitar alterações."
            : $"A ordem de serviço {orderId:D} está com o status: {Describe(status)}.";
        return JsonSerializer.Serialize(new
        {
            message_id = messageId,
            message_type = "SendEmail",
            schema_version = 1,
            order_id = orderId,
            transition_id = root.GetProperty("transition_id").GetGuid(),
            email = new
            {
                type = budget ? "budget_available" : "status_changed",
                toName = customer.Name,
                toEmail = customer.Email,
                subject = budget ? "Orçamento disponível" : "Atualização da ordem de serviço",
                textBody = text
            }
        });
    }

    private static bool SafeHeader(string value, int maximum) => value.Length <= maximum &&
        value.All(character => !char.IsControl(character) && character is not ('\u2028' or '\u2029'));

    private static string Describe(OrderStatus status) => status switch
    {
        OrderStatus.Received => "recebida",
        OrderStatus.InDiagnosis => "em diagnóstico",
        OrderStatus.WaitingForQuote => "aguardando orçamento",
        OrderStatus.WaitingForApproval => "aguardando aprovação",
        OrderStatus.WaitingForExecution => "aguardando execução",
        OrderStatus.InExecution => "em execução",
        OrderStatus.WaitingForPayment => "aguardando pagamento",
        OrderStatus.WaitingForDelivery => "aguardando entrega",
        OrderStatus.Finished => "encerrada",
        OrderStatus.Delivered => "entregue",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };
}

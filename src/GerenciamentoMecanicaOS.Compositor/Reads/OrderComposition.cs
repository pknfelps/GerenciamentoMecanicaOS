using System.Text.Json;

namespace GerenciamentoMecanicaOS.Compositor.Reads;

internal sealed class OrderComposition(IServiceProvider services, ILogger<OrderComposition> logger)
{
    internal const string DependencyUnavailable = "DEPENDENCY_UNAVAILABLE";
    internal const string DataMissing = "DATA_MISSING";
    internal const string NotGenerated = "NOT_GENERATED";
    private static readonly TimeSpan OrderDeadline = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ComplementDeadline = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TotalDeadline = TimeSpan.FromSeconds(4);

    public async Task<CompositionRead<OrderDetails>> FindAsync(Guid orderId, CancellationToken requestToken)
    {
        using var total = BeginDeadline(requestToken, TotalDeadline);
        var initial = await ReadAsync<IOrderReader, OrderReadModel>((reader, ct) => reader.FindAsync(orderId, ct),
            OrderDeadline, total.Token, requestToken);
        if (initial.Value is not { } order)
            return new(null, initial.Unavailable);

        var customerTask = ReadAsync<IAttendanceReader, CustomerReadModel>(
            (reader, ct) => reader.FindCustomerAsync(order.CustomerId, ct), ComplementDeadline, total.Token, requestToken);
        var vehicleTask = ReadAsync<IAttendanceReader, VehicleReadModel>(
            (reader, ct) => reader.FindVehicleAsync(order.VehicleId, ct), ComplementDeadline, total.Token, requestToken);
        var reservationTask = ReadAsync<IReservationReader, ReservationReadModel>(
            (reader, ct) => reader.FindAsync(orderId, ct), ComplementDeadline, total.Token, requestToken);
        var paymentTask = ReadAsync<IPaymentReader, PaymentDetailsReadModel>(
            async (reader, ct) => await reader.GetAsync(orderId, ct), ComplementDeadline, total.Token, requestToken);
        await Task.WhenAll(customerTask, vehicleTask, reservationTask, paymentTask);

        var issues = new List<CompositionIssue>();
        var customer = ReadBlock(await customerTask, issues, "customer", DataMissing);
        var vehicle = ReadBlock(await vehicleTask, issues, "vehicle", DataMissing);
        var reserved = ReadBlock(await reservationTask, issues, "reservation", NotGenerated);
        var payment = ReadBlock(await paymentTask, issues, "payment_details", NotGenerated);
        var reservation = reserved is null ? null : new ReservationDetails(reserved.Status,
            reserved.Services.Select(service => new ServiceReference(service.ServiceId, service.Description,
                service.Quantity, service.Hours, service.PricePerHour)).ToArray(),
            reserved.Materials.Select(material => new MaterialReference(material.MaterialId, material.Name,
                material.Quantity, material.UnitPrice)).ToArray());
        var paymentDetails = payment is null ? null : ComposePayment(order, payment, issues);

        return new(new(order, customer, vehicle, reservation, paymentDetails, IsPartial(issues), issues), false);
    }

    public async Task<OrderSummaryPage?> ListOperationalAsync(int page, int pageSize, CancellationToken requestToken)
    {
        using var total = BeginDeadline(requestToken, TotalDeadline);
        var pageRead = await ReadAsync<IOrderReader, OrderSummaryReadPage>(
            async (reader, ct) => await reader.ListOperationalAsync(page, pageSize, ct), OrderDeadline, total.Token, requestToken);
        if (pageRead.Value is not { } orders)
            return null;
        if (orders.Items.Count == 0)
            return ComposePage(orders, [], []);

        var vehicleIds = orders.Items.Select(order => order.VehicleId).Distinct().ToArray();
        var lookup = await ReadAsync<IAttendanceReader, VehicleLookupReadModel>(
            async (reader, ct) => await reader.LookupVehiclesAsync(vehicleIds, ct), ComplementDeadline, total.Token, requestToken);
        if (lookup.Value is not { } vehicles)
            return ComposePage(orders, [], [new("items.license_plate", DependencyUnavailable)]);

        var plates = vehicles.Vehicles.ToDictionary(vehicle => vehicle.Id, vehicle => vehicle.LicensePlate);
        var issues = new List<CompositionIssue>();
        for (var i = 0; i < orders.Items.Count; i++)
            if (!plates.ContainsKey(orders.Items[i].VehicleId))
                issues.Add(new($"items[{i}].license_plate", DataMissing));
        return ComposePage(orders, plates, issues);
    }

    public async Task<OrderSummaryPage?> FindByPlateAsync(string licensePlate, int page, int pageSize, CancellationToken requestToken)
    {
        using var total = BeginDeadline(requestToken, TotalDeadline);
        var resolved = await ReadAsync<IAttendanceReader, VehicleReadModel>(
            (reader, ct) => reader.FindVehicleByPlateAsync(licensePlate, ct), ComplementDeadline, total.Token, requestToken);
        if (resolved.Unavailable)
            return null;
        if (resolved.Value is not { } vehicle)
            return new([], page, pageSize, 0, false, []);

        var orders = await ReadAsync<IOrderReader, OrderSummaryReadPage>(
            async (reader, ct) => await reader.FindByVehicleAsync(vehicle.Id, page, pageSize, ct),
            OrderDeadline, total.Token, requestToken);
        return orders.Value is { } result
            ? ComposePage(result, new() { [vehicle.Id] = vehicle.LicensePlate }, [])
            : null;
    }

    private static ComposedPaymentDetails? ComposePayment(OrderReadModel order, PaymentDetailsReadModel payment,
        List<CompositionIssue> issues)
    {
        var quote = payment.Quote;
        if ((order.ApprovedQuoteVersion is { } approved &&
                (quote?.Version != approved || quote.Status != "APPROVED")) ||
            (payment.Charge is { } charge && charge.QuoteVersion != quote?.Version) ||
            (payment.Payment is not null && payment.Charge is null))
        {
            issues.Add(new("payment_details", DependencyUnavailable));
            return null;
        }

        if (quote is null)
            issues.Add(new("payment_details.quote", NotGenerated));
        else if (quote.Status == "CHANGES_REQUESTED")
            issues.Add(new("payment_details.next_quote", NotGenerated));
        if (payment.Charge is null)
            issues.Add(new("payment_details.charge", NotGenerated));
        if (payment.Payment is null)
            issues.Add(new("payment_details.payment", NotGenerated));

        return new(quote, payment.Charge, payment.Payment);
    }

    private static OrderSummaryPage ComposePage(OrderSummaryReadPage orders, Dictionary<Guid, string> plates,
        List<CompositionIssue> issues) =>
        new(orders.Items.Select(order => new OrderSummary(order.OrderId, order.Status, order.CreatedAt,
            order.RepairCompletedAt, order.DurationSeconds, plates.GetValueOrDefault(order.VehicleId))).ToArray(),
            orders.Page, orders.PageSize, orders.TotalCount, IsPartial(issues), issues);

    private static bool IsPartial(List<CompositionIssue> issues) => issues.Any(issue => issue.Code == DependencyUnavailable);

    private static T? ReadBlock<T>(CompositionRead<T> read, List<CompositionIssue> issues, string path, string absenceCode)
        where T : class
    {
        if (read.Value is null)
            issues.Add(new(path, read.Unavailable ? DependencyUnavailable : absenceCode));
        return read.Value;
    }

    private async Task<CompositionRead<T>> ReadAsync<TReader, T>(Func<TReader, CancellationToken, Task<T?>> operation,
        TimeSpan timeout, CancellationToken totalToken, CancellationToken requestToken) where TReader : notnull where T : class
    {
        using var deadline = BeginDeadline(totalToken, timeout);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var reader = services.GetRequiredService<TReader>();
            return new(await operation(reader, deadline.Token).WaitAsync(deadline.Token), false);
        }
        catch (Exception exception) when (!requestToken.IsCancellationRequested &&
            exception is (HttpRequestException or JsonException or IOException or OperationCanceledException))
        {
            logger.LogWarning("Falha em leitura de {Reader} ({Failure}).", typeof(TReader).Name, exception.GetType().Name);
            return new(null, true);
        }
    }

    private static CancellationTokenSource BeginDeadline(CancellationToken parent, TimeSpan duration)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(parent);
        deadline.CancelAfter(duration);
        return deadline;
    }
}

internal sealed record CompositionRead<T>(T? Value, bool Unavailable) where T : class;

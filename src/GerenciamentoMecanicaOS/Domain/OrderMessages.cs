namespace GerenciamentoMecanicaOS.Domain;

public enum OrderSignalKind { QuoteIssued, QuoteApproved, ReservationReleased, ReservationReopened, PaymentConfirmed }

public enum SignalResult { Applied, Obsolete, AwaitingPrerequisite }

public sealed record OrderSignal(OrderSignalKind Kind, int QuoteVersion, Guid? OperationId = null, Guid? ChargeId = null);

public sealed record OrderMessage(string MessageType, int QuoteVersion, Guid LockOperationId);

# Contratos SQS de OS

## Mensagens publicadas

| Tipo | Consumidor | Contrato | Exemplo |
| --- | --- | --- | --- |
| `GenerateQuote` | Pagamento | [Esquema v1](v1/GenerateQuote.schema.json) | [JSON](v1/GenerateQuote.example.json) |
| `RepairCompleted` | Catálogo e Estoque | [Esquema v1](v1/RepairCompleted.schema.json) | [JSON](v1/RepairCompleted.example.json) |
| `SendEmail` | EmailFunction | [Esquema v1](v1/SendEmail.schema.json) | [JSON](v1/SendEmail.example.json) |

## Mensagens recebidas

- `ReservationReleased` de Catálogo e Estoque. [Esquema v1](https://github.com/pknfelps/GerenciamentoMecanicaCatalogoEstoque/blob/develop/contracts/sqs/v1/ReservationReleased.schema.json)
- `ReservationReopened` de Catálogo e Estoque. [Esquema v1](https://github.com/pknfelps/GerenciamentoMecanicaCatalogoEstoque/blob/develop/contracts/sqs/v1/ReservationReopened.schema.json)
- `ReservationCompensated` de Catálogo e Estoque. [Esquema v1](https://github.com/pknfelps/GerenciamentoMecanicaCatalogoEstoque/blob/develop/contracts/sqs/v1/ReservationCompensated.schema.json)
- `QuoteIssued` de Pagamento. [Esquema v1](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/blob/develop/contracts/sqs/v1/QuoteIssued.schema.json)
- `QuoteApproved` de Pagamento. [Esquema v1](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/blob/develop/contracts/sqs/v1/QuoteApproved.schema.json)
- `PaymentConfirmed` de Pagamento. [Esquema v1](https://github.com/pknfelps/GerenciamentoMecanicaPagamento/blob/develop/contracts/sqs/v1/PaymentConfirmed.schema.json)

## Compatibilidade

Os contratos começam em `schema_version: 1`. O consumidor aceita a ausência de campos opcionais conhecidos e ignora campos adicionais desconhecidos. Campos obrigatórios mantêm o mesmo tipo e significado dentro da versão.

Para uma mudança incompatível, publique um novo esquema e implante primeiro o consumidor com leitores para as duas versões. Depois publique a nova versão no produtor, mantendo o leitor anterior durante a janela de retenção e redrive.

Se a versão for desconhecida, o leitor devolve um erro com `message_type` e `schema_version`. O consumidor deve registrar esses campos e deixar a mensagem seguir a política de retentativa e DLQ. O `message_id` do corpo permanece o mesmo em cada reenvio.

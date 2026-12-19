# Andamento e duração das etapas de OS — REQ-10-05

[README](../README.md) · [Observabilidade](observabilidade.md) · [Implementação](../src/GerenciamentoMecanicaOS/Infrastructure/Observability/OrderBusinessTelemetry.cs) · [Ponto de confirmação](../src/GerenciamentoMecanicaOS/Infrastructure/PostgreSqlOrderStore.cs) · [Testes](../tests/GerenciamentoMecanicaOS.Tests/OrderBusinessTelemetryTests.cs) · [Evidências](evidencias/req-10-05.md) · [Notion](https://app.notion.com/p/42490f7d0db6811080a8c63e81c6845a)

## Fonte e momento de emissão

`orders.status` é o estado atual e `order_status_history` é a fonte da sequência e dos horários de cada OS. As consultas existentes de status/detalhes continuam sendo a fonte individual de negócio. A instrumentação é observacional: não cria uma segunda projeção de estado nem altera contratos, mensagens, schema, permissões ou decisões de negócio.

CreateAsync e MutateCoreAsync observam a transição somente depois do commit de estado/histórico/inbox/outbox. O INSERT devolve a sequência e o horário efetivamente persistidos, inclusive o ajuste monotônico de relógio já existente. Um resultado sem transição, uma operação recusada, um rollback ou uma mensagem repetida/obsoleta não emitem novos sinais de transição. Isso também vale após recriar o host: a decisão usa o histórico e a inbox persistidos, sem cache de IDs na instrumentação.

Cada transição confirmada gera o log estruturado de evento 2050 e um span Internal `order transition` da fonte `Mecanica.Orders`, sujeito à amostragem existente. O span é filho da atividade corrente e mantém os UUIDs técnicos relevantes: order_id, transition_id, message_id, operation_id, charge_id e quote_version, além da sequência, estados, motivo, etapa e resultado. Não modifica o contexto já persistido na outbox pela REQ-10-03. O consumo individual/em lote continua no escopo da REQ-10-04.

Console e OTLP preservam somente os campos técnicos autorizados. Os campos previous_status/new_status/reason/stage/outcome usam listas fechadas; sequence/quote_version são inteiros positivos e occurred_at precisa ser DateTime UTC válido. Mensagem livre, contato, documento, payload, headers, baggage e tracestate não são preservados. O log inclui o horário de ocorrência persistido separadamente do horário de emissão; em concorrência, ordenar por sequence para reconstruir a OS.

## Instrumentos e marcos

O meter é `Mecanica.Orders`; os nomes de criação e histogramas da Fase 3 foram reaproveitados. Identidade, ambiente, versão de build e Pod continuam nos recursos OTLP da REQ-10-02 (`service.name=mecanica-os`).

| Instrumento | Unidade | Fonte/semântica |
| --- | --- | --- |
| `mecanica.orders.created` | `{order}` | Uma abertura Received/OrderCreated confirmada; outcome=created. |
| `mecanica.orders.transitions` | `{transition}` | Uma entrada confirmada em estado; stage, outcome, previous.status e status. |
| `mecanica.orders.stage.duration` | `s` | Intervalo concluído de diagnóstico, execução ou espera de entrega; stage/outcome, e completion.reason na entrega. |
| `mecanica.orders.service.duration` | `s` | Abertura Received/OrderCreated até ServiceCompleted; outcome=completed. |
| `mecanica.orders.telemetry.failures` | `{failure}` | Falha local ao observar um commit, incluindo leitura/validação de duração; outcome=failure. |

O contador de transições mede entradas durante a janela de coleta; não é o estoque atual de OSs por estado. A última consulta do [SQL de referência](consultas/req-10-05-etapas.sql) calcula o estoque diretamente de orders. Não somar entradas em estado para inferir quantas OSs continuam nele.

| stage da duração | Início persistido | Fim persistido | O que está incluído |
| --- | --- | --- | --- |
| `diagnosis` | Entrada em InDiagnosis | InDiagnosis → WaitingForQuote/DiagnosisCompleted | Diagnóstico até a confirmação do bloqueio da reserva. A emissão assíncrona do orçamento ocorre depois deste marco. |
| `execution` | Entrada em InExecution | InExecution → WaitingForPayment/ServiceCompleted | Reparo até a conclusão técnica. Não inclui o pagamento. |
| `delivery_wait` | Entrada em WaitingForDelivery/PaymentConfirmed | WaitingForDelivery → Delivered/VehicleDelivered | Espera depois do pagamento confirmado até a entrega; completion.reason=service_completed. |
| serviço completo | Abertura Received/OrderCreated | ServiceCompleted | Esperas e ciclos anteriores à conclusão técnica. Exclui pagamento e entrega. |

Uma reabertura ou compensação que devolve a OS ao diagnóstico inicia outro intervalo; a medição seguinte usa o predecessor da nova conclusão, não o primeiro diagnóstico. BudgetRejected/Finished não conclui reparo e não gera amostra de execução, serviço completo ou entrega. O fluxo atual não entrega uma OS encerrada por recusa; a antiga série delivery_wait/completion.reason=budget_rejected não recebe pontos novos.

Todas as durações vêm do histórico persistido, não do tempo da requisição. Zero real é aceito. Origem/predecessor ausentes, estado/motivo incompatível, data não UTC ou intervalo invertido descartam a amostra e sinalizam falha de observação. A espera pela decisão de cada versão do orçamento será medida por Pagamento na REQ-10-06, com issued_at/decided_at; não é substituída por uma duração de requisição de OS.

## Dimensões e falha de observação

As dimensões dos instrumentos ficam restritas a stage, outcome, previous.status, status e completion.reason; seus valores são produzidos por mapeamentos fechados. A view aplica TagKeys tanto aos contadores quanto aos histogramas, com agregação adequada ao tipo. Somente histogramas recebem buckets explícitos de segundos de zero a uma semana, com bucket superior aberto; não se corta uma duração maior. Exemplares continuam desabilitados. A [API de views do SDK](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/docs/metrics/customizing-the-sdk/README.md) define a filtragem e a configuração de agregação por instrumento.

IDs de caso não são dimensões de métricas. Os testes verificam valores/tags no MeterListener e enviam OTLP HTTP/protobuf real a um receptor local, incluindo uma tentativa de acrescentar order_id/document em um contador: a view os remove. Logs e spans continuam correlacionáveis pelos UUIDs técnicos permitidos.

Após o commit, somente uma transição que conclui um dos intervalos e tem um histograma habilitado executa uma leitura adicional: origem, predecessor e a própria sequência (até três linhas, inclusive quando há transições posteriores). A conexão já está aberta; CommandTimeout e token de medição têm orçamento de um segundo, sujeitos ao cancelamento/encerramento do driver. Sem histogramas habilitados, essa consulta não é feita. Uma falha da leitura ou do observador não altera o sucesso já confirmado, não emite zero artificial e registra o evento técnico 2051 e telemetry.failures quando o próprio observador ainda permite.

Esses sinais preservam a semântica de melhor esforço da Fase 3: interrupção entre commit e emissão, falha do exporter ou perda de batch podem perder amostras. Não há outbox de telemetria, replay, backfill ou garantia de entrega única no destino. Reentrega de negócio não refaz métricas de uma transição já confirmada. O estado/histórico é a fonte para reconciliar um caso.

## Consultas de referência

[req-10-05-etapas.sql](consultas/req-10-05-etapas.sql) é somente leitura e usa @OrderId como UUID vinculado por Npgsql/Dapper. Retorna o estado individual, os intervalos concluídos por ocorrência e a contagem atual por estado. Os testes completos executam o arquivo com o papel de aplicação e conferem as mesmas durações emitidas, inclusive zero.

As consultas NRQL abaixo estão preparadas para a próxima subida; não foram executadas contra New Relic nesta rodada. Usam nomes próprios de OS e as dimensões emitidas. Agregar a média a partir das observações do histograma entre réplicas, sem calcular média de médias. O [mapeamento OTLP de métricas no New Relic](https://docs.newrelic.com/docs/opentelemetry/best-practices/opentelemetry-best-practices-metrics/) descreve sums e histogramas; a [correlação de logs](https://docs.newrelic.com/docs/opentelemetry/best-practices/opentelemetry-best-practices-logs/) usa trace.id/span.id nativos.

```sql
SELECT sum(`mecanica.orders.created`) AS 'Aberturas'
FROM Metric WHERE `service.name` = 'mecanica-os' AND `deployment.environment.name` = 'hom'
SINCE 30 minutes ago
```

```sql
SELECT sum(`mecanica.orders.transitions`) AS 'Entradas no estado'
FROM Metric WHERE `service.name` = 'mecanica-os' AND `deployment.environment.name` = 'hom'
FACET stage, outcome, status SINCE 30 minutes ago
```

```sql
SELECT average(`mecanica.orders.stage.duration`) AS 'Média em segundos',
       count(`mecanica.orders.stage.duration`) AS 'Intervalos concluídos'
FROM Metric WHERE `service.name` = 'mecanica-os' AND `deployment.environment.name` = 'hom'
FACET stage SINCE 30 minutes ago
```

```sql
SELECT occurred_at, sequence, previous_status, new_status, reason, stage, outcome,
       transition_id, message_id, operation_id, charge_id, `trace.id`, `span.id`
FROM Log WHERE `service.name` = 'mecanica-os' AND `deployment.environment.name` = 'hom'
AND order_id = 'SUBSTITUIR_PELO_UUID_TECNICO' AND sequence IS NOT NULL
SINCE 1 hour ago ORDER BY sequence LIMIT 200
```

## Reprodução e aceite integrado

Docker deve estar ativo. Preparar SQS local pelo guia de Infraestrutura com `local/saga/sqs.py up --include-email --smoke`; definir SAGA_SQS_TEST_MANIFEST para o endpoints.json gerado e executar a solução OS completa. ORDER_TELEMETRY_EVIDENCE_DIRECTORY pode indicar uma pasta absoluta de artefatos para os resultados efetivos dos testes, sem payloads privados. O Compositor participa da regressão por compilar a mesma versão do sanitizador; a suíte completa de Pagamento com SagaIntegration/BddMercadoPago confere a integração com OS.

A evidência local inclui fluxo HTTP/consumo com PostgreSQL real, reentrega e redrive SQS, rollback, recriação do host, callbacks falhos, leitura recusada depois do commit, consultas SQL e receptor OTLP loopback. Os dados são sintéticos. Hom continua desmontado: confirmar rede/identidade/ingestão no Collector/New Relic e o recorte de painéis pertence às REQs 10-01/09/11 na próxima subida. Não se criaram dashboards, alertas, recursos AWS ou testes de disponibilidade nesta tarefa.

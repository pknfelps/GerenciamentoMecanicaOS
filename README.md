# OS

O serviço é proprietário da abertura, do diagnóstico, do reparo, da entrega e do histórico das ordens. O compositor tem seu próprio executável na mesma solução.

## Topologia e propriedade

[Visão geral da arquitetura](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/docs/arquitetura/README.md) · [Topologia e propriedade](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/docs/arquitetura/topologia.md) · [Integrações HTTP/SQS](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/docs/arquitetura/integracoes.md) · [Guia de SQS local e resultados](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/local/saga/README.md).

OS mantém seu workload, schema/carga em `mecanica_os`, outbox, entrada SQS e DLQ. O Compositor tem `Dockerfile.compositor`, imagem, Deployment, Services, ServiceAccount e workflows próprios no mesmo repositório, com namespace e identidade de deploy independentes. Ele consulta as quatro APIs por HTTPS e não possui banco ou fila.

## Participação na Saga

OS é responsável pelo status e pelo histórico. Persiste cada transição com as referências da operação e a mensagem de saída ou a confirmação recebida. A conclusão do diagnóstico publica `GenerateQuote`, e a conclusão do reparo publica `RepairCompleted`.

[Coreografia e diagramas](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/docs/arquitetura/saga.md) · [Contratos SQS](contracts/sqs/README.md) · [Perfil local da Saga](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/db2161810222b800d02b17382695a87affbfb2b2/local/saga/README.md)

## Build e execução local

Com o SDK do .NET 10, compile a solução e aplique o schema em um database PostgreSQL vazio de OS.

~~~bash
dotnet build GerenciamentoMecanicaOS.slnx -c Release
psql -X --set=ON_ERROR_STOP=on --single-transaction --dbname=mecanica_os \
  --username=mecanica_os_init --file=sql/Init.sql --file=sql/GrantApplicationAccess.sql
~~~

Use um database vazio com os dois papéis provisionados. Para desenvolvimento com um único usuário local, aplique `sql/Init.sql` como o proprietário do database.

O workflow de deploy usa os SQLs deste repositório, na mesma revisão da aplicação, para rodar o Job PostgreSQL antes do rollout. O Job aplica `sql/Init.sql` e `sql/GrantApplicationAccess.sql` com o papel de inicialização e executa `sql/VerifyReadiness.sql` com o papel de aplicação. Ao alterar a consulta de readiness da aplicação, atualize a verificação SQL junto.

Configure `ConnectionStrings__DefaultConnection` com o papel `mecanica_os_app` no database de OS e `Jwt__Issuer`, `Jwt__Audience` e `Jwt__Key` para a validação atual da identidade do usuário. Use a chave fornecida pelo ambiente.

~~~bash
dotnet run --project src/GerenciamentoMecanicaOS --no-launch-profile -- --urls http://127.0.0.1:8080
dotnet run --project src/GerenciamentoMecanicaOS.Compositor --no-launch-profile -- --urls http://127.0.0.1:8081
~~~

`GET /health/live` verifica o processo de cada aplicação. Em OS, `GET /health/startup` confirma que a configuração inicial foi carregada e `GET /health/ready` verifica o acesso ao schema de OS, à inbox e à outbox no PostgreSQL.

## Imagem e Kubernetes

~~~bash
docker build -t mecanica/os:local .
kubectl kustomize deploy/kubernetes/overlays/hom
kubectl kustomize deploy/kubernetes/overlays/prd
~~~

Os overlays usam o namespace e o ServiceAccount `os`. O deploy substitui `pending` pelo digest publicado em `mecanica/os`. O Deployment executa a API HTTP, o consumidor SQS e o publicador da outbox no mesmo processo. O ConfigMap define a fila de entrada e os destinos de publicação por ambiente.

OS lê `/mecanica/<ambiente>/database/os` e `/mecanica/<ambiente>/base/jwt` via Pod Identity. A imagem valida o certificado e o hostname do PostgreSQL com a CA regional do RDS. O comando `--resume-outbox` usa a mesma configuração de banco do Deployment. A disponibilidade das filas é verificada na subida do ambiente. A readiness usa o PostgreSQL, onde a outbox mantém os registros quando o envio ao SQS precisa ser retomado.

## Compositor de leitura

O projeto `GerenciamentoMecanicaOS.Compositor` tem configuração e publicação próprias. Os clientes de leitura usam as bases HTTP de OS, Atendimento, Catálogo e Estoque e Pagamento. Configure `ReadServices__Orders`, `ReadServices__Attendance`, `ReadServices__CatalogStock` e `ReadServices__Payment` com as URLs base HTTPS dos serviços ou endereços HTTP em loopback para testes locais.

~~~bash
dotnet publish src/GerenciamentoMecanicaOS.Compositor -c Release
dotnet test tests/GerenciamentoMecanicaOS.Compositor.Tests -c Release
~~~

O build e os overlays do Compositor são independentes dos de OS.

~~~bash
docker build -f Dockerfile.compositor -t mecanica/compositor:local .
kubectl kustomize deploy/kubernetes/compositor/overlays/hom
kubectl kustomize deploy/kubernetes/compositor/overlays/prd
~~~

O deploy recebe o digest de `mecanica/compositor` e usa o Deployment, o contêiner e a ServiceAccount `compositor` no namespace `compositor`. O Pod projeta um token de leitura para cada API. A aplicação lê o Secret JWT do ambiente via Pod Identity na inicialização.

`/health/startup` e `/health/live` verificam o processo. `/health/ready` exige a configuração de identidade e a prontidão da API de OS. As fontes complementares seguem a política de resposta parcial.

O compositor expõe `GET /Orders/{id}/details`, `GET /Orders/operational` e `GET /Orders?vehicleLicensePlate=ABC1D23` ao perfil `Mechanic`. A fila e a busca aceitam `page` e `pageSize`, com página inicial 1 e tamanho padrão 20. O detalhe consulta OS primeiro e complementa em paralelo. Respostas parciais apontam os blocos indisponíveis em `issues`.

Até a integração com o Gateway, configure os mesmos valores de `Jwt__Issuer`, `Jwt__Audience` e `Jwt__Key` do ambiente para validar o usuário na entrada. Configure `ReadServices__ServiceAccountTokens__Orders`, `ReadServices__ServiceAccountTokens__Attendance`, `ReadServices__ServiceAccountTokens__CatalogStock` e `ReadServices__ServiceAccountTokens__Payment` com os caminhos absolutos dos arquivos projetados para cada destinatário. O compositor lê esses tokens a cada chamada.

O compositor espera `GET /internal/orders/operational?page=1&pageSize=20` com a fila já ordenada antes da paginação e `GET /internal/orders?vehicleId=...&page=1&pageSize=20` para a busca por veículo, que inclui ordens encerradas. Ambas devolvem `items`, `page`, `page_size` e `total_count`. A fila usa `POST /internal/vehicles/lookup` para obter as placas da página em uma chamada.

Os testes da composição usam respostas HTTP simuladas e dispensam PostgreSQL e Docker.

O [OpenAPI das consultas internas](contracts/http/v1/orders.openapi.yaml) descreve o detalhe, as páginas da fila e da busca por veículo para o Compositor e a consulta de titularidade para Pagamento. A fila mantém as prioridades do legado. WaitingForQuote e WaitingForPayment compartilham a última prioridade. Dentro de cada prioridade, a OS mais antiga aparece primeiro. A busca por veículo exibe as ordens mais recentes primeiro. A duração representa segundos inteiros entre a abertura e a conclusão do reparo.

## Ciclo e rotas de OS

| Operação | Rota e resposta de sucesso |
| --- | --- |
| Abrir com UUIDs válidos de cliente ativo e veículo vinculado | `POST /Orders`, `201` |
| Consultar o andamento como Mechanic ou Customer titular e ativo | `GET /Orders/{id}/status`, `200` |
| Iniciar diagnóstico | `PATCH /Orders/{id}/diagnosis/start`, `204` |
| Adicionar ou remover itens | `POST` ou `PATCH` em `/Orders/{id}/services` e `/Orders/{id}/materials`, `200` para inclusão e `204` para remoção |
| Concluir diagnóstico com levantamento e bloqueio confirmados | `PATCH /Orders/{id}/diagnosis/complete`, `202 WaitingForQuote` |
| Iniciar ou concluir execução | `PATCH /Orders/{id}/execution/start` e `/Orders/{id}/execution/complete`, `204` |
| Entregar após confirmação do pagamento | `PATCH /Orders/{id}/delivery`, `204` |

A abertura aceita itens iniciais para o levantamento. A confirmação da reserva ocorre durante o diagnóstico. Uma falha de confirmação preserva a operação pendente e as quantidades anteriores. A retentativa do mecânico reusa o mesmo identificador de operação.

A emissão confirmada muda a ordem para `WaitingForApproval`. A aprovação autoriza o reparo. Uma confirmação de reabertura da reserva retorna a ordem ao diagnóstico. Uma confirmação de liberação por recusa definitiva encerra a ordem em `Finished` com motivo `BudgetRejected`. A conclusão do reparo registra `WaitingForPayment` e `RepairCompleted`. Pagamento confirmado para a versão aprovada habilita a entrega em `WaitingForDelivery`.

O banco guarda UUIDs de cliente e veículo, IDs e quantidades dos itens e as referências técnicas necessárias. O histórico registra transições com sequência, UTC e a referência da cobrança na confirmação financeira. O histórico vincula a versão, a operação e a mensagem quando elas participam da transição. A mensagem corresponde à confirmação recebida ou ao evento criado na própria transação, como `GenerateQuote`. A view `order_timeline` deriva a abertura, a conclusão do reparo e a duração a partir do histórico. A duração fica vazia enquanto o reparo não foi concluído, inclusive em ordens encerradas por recusa do orçamento. A atualização do estado, do histórico e das mensagens `GenerateQuote` e `RepairCompleted` ocorre em uma transação local.

## Integrações e testes

OS consulta `GET /Customers?id=...` e `GET /Vehicles?id=...` separadamente antes de gravar a ordem. Configure `Attendance__BaseUrl` com o endereço HTTPS de Atendimento e `Attendance__ServiceAccountTokenFile` com o arquivo do token projetado para a audiência de Atendimento. OS lê o arquivo a cada chamada para acompanhar a rotação. Uma lista vazia representa cadastro ausente. Falhas na consulta ou respostas incompatíveis com o cadastro solicitado retornam `503`.

Configure `CatalogStock__BaseUrl` com a URL base HTTPS de Catálogo e Estoque e `CatalogStock__ServiceAccountTokenFile` com o caminho absoluto do token projetado para a audiência `mecanica:catalogo-estoque`. Use a ServiceAccount de OS. As chamadas leem o token a cada envio e têm timeout de dois segundos.

O ajuste envia a composição final pela rota `PUT /internal/reservations/{order_id}`. A OS grava a pendência antes da chamada e confirma as quantidades após validar a resposta. Uma recusa de negócio confirmada encerra a pendência e é devolvida com o código e o motivo. Timeout ou resposta inconclusiva retorna `504` e preserva as quantidades anteriores. O mecânico retoma a operação repetindo a mesma requisição de edição.

~~~bash
dotnet test GerenciamentoMecanicaOS.slnx -c Release
~~~

Os testes HTTP usam PostgreSQL 16.15 descartável via Testcontainers e simulam os serviços externos. Para usar PostgreSQL local, aponte `OS_TEST_DB_CONNECTION` para a conexão de inicialização de um database descartável e vazio. Defina também `OS_TEST_APP_DB_CONNECTION` para exercitar o papel de aplicação provisionado nesse database.

### Cobertura de linhas

Com o `dotnet-coverage` disponível e as dependências locais dos testes acima em execução, rode na raiz:

```sh
dotnet build GerenciamentoMecanicaOS.slnx -c Release
dotnet-coverage collect "dotnet test GerenciamentoMecanicaOS.slnx -c Release --no-build --no-restore" --settings coverage.config.xml --output artifacts/coverage/OS.cobertura.xml --output-format cobertura
```

O relatório Cobertura conta as linhas executáveis e cobertas do assembly `GerenciamentoMecanicaOS`.
O filtro exclui assemblies de teste e dependências externas. O código marcado como gerado também fica fora da medição. A solução executa os testes do Compositor em conjunto. A CI mantém o gate de cobertura global de OS e coleta a cobertura do Compositor com `coverage.sonar.config.xml` para a análise de código novo no SonarQube Cloud.

Para incluir os testes do SQS na coleta, defina `SAGA_SQS_TEST_MANIFEST` conforme a seção [Publicador da outbox](#publicador-da-outbox).

## Publicador da outbox

Ative o publicador com `Outbox__Enabled=true`, configure `Outbox__Region` e informe os nomes das filas em `Outbox__QueueNames__GenerateQuote`, `Outbox__QueueNames__RepairCompleted` e `Outbox__QueueNames__SendEmail`. As três rotas são obrigatórias. O processo usa as credenciais AWS do workload.

Cada transição efetiva, incluindo a abertura, grava uma intenção `SendEmail` na mesma transação do estado, histórico e inbox. Uma reentrega já processada ou superada não cria outra intenção. O registro inicial contém somente UUID do cliente, status, versão e UUID da transição. O publicador consulta nome/e-mail em Atendimento com o cliente HTTP autenticado existente e prepara o contrato SQS v1. `WaitingForApproval` gera `budget_available`; os demais estados geram `status_changed`. O conteúdo orienta a consulta ao sistema, sem copiar preços ou dados financeiros.

O envelope preparado fica salvo na própria outbox antes do envio e é reutilizado nas tentativas, preservando destinatário, corpo e `message_id`. Falha de consulta ou contato inválido não publica e segue a mesma política de tentativas/retomada; não desfaz uma transição já confirmada. O papel de aplicação precisa do `UPDATE(payload)` concedido por `sql/GrantApplicationAccess.sql`, aplicado pelo Job na inicialização do database vazio da próxima subida. O Job rejeita um schema já inicializado com outro hash; esta entrega segue a recriação limpa do ambiente. Não há tabela ou migração nova.

Na próxima subida, aplique primeiro o bootstrap de Infraestrutura, depois provisione/publique a EmailFunction consumidora e então publique OS. O transporte SQS/SMTP opera com entrega ao menos uma vez: o envio pode se repetir se o SMTP aceitar e a confirmação se perder. A deduplicação da transição não promete envio SMTP exatamente uma vez.

O publicador confirma cada registro após a resposta do SQS. As cinco tentativas usam o mesmo `message_id`, com intervalos de um, dois, quatro e oito segundos após falhas. Ao esgotar as tentativas, o registro guarda o motivo em `last_error` e fica em `FAILED`.

Com a conexão do papel de aplicação configurada, retome um registro `FAILED` por UUID. O comando reagenda o mesmo registro para o publicador.

~~~bash
dotnet run --project src/GerenciamentoMecanicaOS --no-launch-profile -- --resume-outbox <message-id>
~~~

Os testes de integração com AWS Emulator usam `SAGA_SQS_TEST_MANIFEST` com o caminho do `endpoints.json` gerado por `python local/saga/sqs.py up --include-email` em Infraestrutura. Execute a suíte de OS separadamente da suíte da EmailFunction, pois ambas usam a fila operacional local.

## Consumidor SQS

Ative o consumidor com `Inbox__Enabled=true`, `Inbox__Region` e `Inbox__QueueName`, usando o nome da fila de entrada deste serviço. Quando os dois processos estiverem ativos, configure a mesma região para `Inbox` e `Outbox`.

Quando a emissão do orçamento é compensada, a OS volta de `WaitingForQuote` a `InDiagnosis` após receber `ReservationCompensated` para a versão e o bloqueio atuais. O histórico registra `ReservationCompensated`. Com `REOPENED`, o mecânico pode revisar a reserva existente. Com `ABSENT`, pode recriá-la com os itens do levantamento. A próxima conclusão do diagnóstico solicita uma nova versão do orçamento com um novo bloqueio.

O consumidor usa long polling e confirma a mensagem após aplicar a transação ou identificar que o evento já foi processado ou superado. Mensagens que aguardam uma etapa e mensagens inválidas seguem a visibilidade e o redrive configurados na fila. Use `SAGA_SQS_TEST_MANIFEST` para testar com o perfil local da Saga.


## Descarte

O fluxo manual de remoção de workloads e recursos próprios está descrito em [Descarte do ambiente](deploy/DESTROY.md).

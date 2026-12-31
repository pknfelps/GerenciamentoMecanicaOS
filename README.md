# OS e Compositor

## Responsabilidade

OS mantém a abertura, o diagnóstico, a execução, a entrega e o histórico das ordens em .NET 10/PostgreSQL. O database `mecanica_os` guarda UUIDs de cliente/veículo, IDs e quantidades dos itens, referências de reserva/orçamento/cobrança, operações pendentes, inbox e outbox. Atendimento fornece o cadastro, Catálogo e Estoque mantém preços/saldo/reservas, e Pagamento administra orçamento/cobrança/recebimento. OS não lê diretamente os bancos desses serviços.

O mesmo repositório contém o **Compositor**, executável de leitura com imagem, Deployment, namespace, identidade e pipelines próprios. Ele reúne consultas de OS, Atendimento, Catálogo e Estoque e Pagamento para o mecânico, sem banco ou fila próprios. Os dois workloads não fazem rollout conjunto implícito.

## Arquitetura e integrações

[Visão geral](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/arquitetura/README.md) · [Topologia e proprietários](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/arquitetura/topologia.md) · [HTTP, Invoke e SQS](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/arquitetura/integracoes.md)

### Dados, chamadas e histórico

O [SQL de OS](sql/Init.sql) instala `orders`, itens, `order_status_history`, `order_timeline`, `order_reservation_operations`, `order_outbox` e `order_processed_messages`. O schema inicial não contém uma OS de demonstração. BancoDados provisiona RDS/database/papéis, e OS instala seu SQL e os [grants de aplicação](sql/GrantApplicationAccess.sql). O histórico registra sequência, UTC, estado anterior/novo e referências de versão, operação, mensagem e cobrança quando participam da transição. A view deriva abertura/conclusão técnica/duração; a duração fica vazia enquanto o reparo não termina, inclusive na recusa do orçamento.

| Chamador → destino | Uso e configuração |
| --- | --- |
| OS → Atendimento | `GET /Customers?id=...` e `GET /Vehicles?id=...` separados, validando cadastro ativo e vínculo antes de abrir a OS. `Attendance__BaseUrl` HTTPS e `Attendance__ServiceAccountTokenFile` absoluto. |
| OS → Catálogo e Estoque | Consultar, ajustar (`PUT /internal/reservations/{order_id}`) e bloquear a reserva. `CatalogStock__BaseUrl` HTTPS e `CatalogStock__ServiceAccountTokenFile` absoluto. |
| Compositor → quatro APIs | Leituras com as quatro bases `ReadServices__Orders`, `Attendance`, `CatalogStock`, `Payment` e tokens por destinatário. Em AWS usa HTTPS/ServiceAccount; HTTP loopback é aceito para ensaios com fontes simuladas. |
| Pagamento/Compositor → OS | Leituras internas de titularidade/estado financeiro ou composição, conforme [contrato interno](contracts/http/v1/orders.openapi.yaml) e política de cada operação. |

Tokens projetados são lidos a cada chamada para acompanhar rotação. As audiências são específicas do receptor, como `mecanica:atendimento` e `mecanica:catalogo-estoque`, com TokenReview e autorização por ServiceAccount. Os clientes de reserva usam timeout de dois segundos. Falhas de cadastro/respostas incompatíveis retornam 503; timeout ou resultado inconclusivo de ajuste retorna 504 e preserva a operação pendente e as quantidades anteriores. A repetição da mesma edição recupera a operação pelo identificador original.

### Coreografia, confirmação e notificações

A coreografia mantém a decisão de cada efeito junto aos dados do proprietário. OS grava estado, histórico e evento de saída na mesma transação; a confirmação recebida também participa da transação local. Consumidores deduplicam por `message_id` e conferem estado, versão e operação antes de avançar. [Fluxos completos de sucesso, revisão, recusa e compensação](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/arquitetura/saga.md).

| Etapa | Condição de avanço |
| --- | --- |
| Abertura e diagnóstico | Recebimento → `Received`; início → `InDiagnosis`. Ajustes e bloqueio precisam de confirmação da reserva. |
| Diagnóstico concluído | Grava `WaitingForQuote` e `GenerateQuote`; `QuoteIssued` correspondente habilita `WaitingForApproval`. |
| Decisão | `QuoteApproved` habilita `WaitingForExecution`. `ReservationReopened` retorna ao diagnóstico; `ReservationReleased` encerra em `Finished`, motivo `BudgetRejected`. |
| Compensação da emissão | `ReservationCompensated` da versão/bloqueio vigentes retorna de `WaitingForQuote` a `InDiagnosis`. `REOPENED` permite revisar; `ABSENT`, recriar a reserva. A próxima conclusão usa novo bloqueio/versão. |
| Reparo concluído | Grava `WaitingForPayment` e `RepairCompleted`. Catálogo confirma o consumo antes de Pagamento iniciar a cobrança. |
| Quitação e entrega | `PaymentConfirmed` para a versão aprovada habilita `WaitingForDelivery`; a ação do mecânico registra `Delivered`. |

OS publica `GenerateQuote` para Pagamento, `RepairCompleted` para Catálogo e Estoque e `SendEmail` para EmailFunction. Recebe `QuoteIssued`, `QuoteApproved`, `PaymentConfirmed`, `ReservationReleased`, `ReservationReopened` e `ReservationCompensated`. [Schemas e exemplos por mensagem/versão](contracts/sqs/README.md).

Cada transição efetiva, inclusive a abertura, grava uma intenção `SendEmail`. Uma reentrega já aplicada ou superada não cria outra intenção. O publicador consulta nome/e-mail em Atendimento, prepara e persiste o envelope antes de enviá-lo, preservando destinatário, corpo e `message_id` nas tentativas. `WaitingForApproval` gera `budget_available`; os demais estados, `status_changed`, sem copiar valores financeiros. Falha de contato/consulta não desfaz a transição confirmada. SQS/SMTP operam com possibilidade de repetição; a deduplicação da transição não garante envio SMTP exatamente uma vez.

Outbox tenta até cinco vezes, com intervalos de 1, 2, 4 e 8 segundos; ao esgotar, mantém `FAILED` e `last_error`. O consumidor confirma após aplicar a transação ou reconhecer repetição/etapa superada; mensagens ainda pendentes seguem a política de visibilidade/DLQ. [Retomada, redrive e compensação](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/operations/saga-recovery.md).

### Compositor de leitura

| Endpoint do Compositor, perfil Mechanic | Comportamento |
| --- | --- |
| `GET /Orders/{id}/details` | Consulta OS primeiro e complementa em paralelo. Resposta parcial identifica os blocos em `issues`. |
| `GET /Orders/operational?page=1&pageSize=20` | Fila operacional ordenada por OS antes da paginação; resolve placas em lote por Atendimento. |
| `GET /Orders?vehicleLicensePlate=ABC1D23&page=1&pageSize=20` | Resolve veículo e consulta suas ordens, incluindo encerradas, das mais recentes para as mais antigas. |

Página mínima 1, tamanho padrão 20, permitido de 1 a 100. A fila preserva prioridades operacionais; `WaitingForQuote` e `WaitingForPayment` dividem a última prioridade, com a OS mais antiga primeiro em cada prioridade. Campos de duração representam segundos inteiros entre abertura e conclusão técnica. O Compositor não faz escritas ou transições da Saga.

## Como executar localmente

Pré-requisitos: SDK .NET 10, PostgreSQL/`psql`; PostgreSQL 16.15 é a referência RDS/Testcontainers. Docker Linux e o perfil central são necessários para os ensaios SQS/outbox com contêineres. Os exemplos abaixo são PowerShell na raiz de OS.

### Preparar o database e uma fixture de consulta

Em instância local descartável, com esses nomes ainda disponíveis, conecte como administrador:

```powershell
$env:PGHOST = '127.0.0.1'
$env:PGPORT = '5432' # Ajuste à instância local.
psql -X --username postgres --dbname postgres --set=ON_ERROR_STOP=1
```

No console `psql`:

```sql
CREATE ROLE mecanica_os_init LOGIN PASSWORD 'os-init-local';
CREATE ROLE mecanica_os_app LOGIN PASSWORD 'os-app-local';
CREATE DATABASE mecanica_os OWNER mecanica_os_init;
\q
```

Instale schema/grants no database vazio e confirme os acessos:

```powershell
$env:PGUSER = 'mecanica_os_init'
$env:PGPASSWORD = 'os-init-local'
psql -X --set=ON_ERROR_STOP=1 --single-transaction --dbname=mecanica_os --file=sql/Init.sql --file=sql/GrantApplicationAccess.sql
if ($LASTEXITCODE -ne 0) { throw 'Falha ao inicializar OS no database vazio.' }
$env:PGUSER = 'mecanica_os_app'
$env:PGPASSWORD = 'os-app-local'
psql -X --set=ON_ERROR_STOP=1 --dbname=mecanica_os --file=sql/VerifyReadiness.sql
if ($LASTEXITCODE -ne 0) { throw 'Papel app sem acesso ao schema de OS.' }
Remove-Item Env:PGPASSWORD
```

Para reproduzir **somente a consulta de status**, adicione a fixture abaixo como o papel init no database local preparado. Ela não executa abertura pela API, confirmação de cadastro/reserva ou publicação de outbox; é um registro de leitura para o ensaio documental. O SQL de produção continua sem seed de OS.

```powershell
psql -X --username mecanica_os_init --dbname mecanica_os --set=ON_ERROR_STOP=1
```

```sql
BEGIN;
INSERT INTO orders(id,customer_id,vehicle_id,status,reservation_confirmed,quote_version)
VALUES ('41414141-4141-4141-8141-414141414141','445b6ba5-523b-426f-9aaa-164754c203ca','60ec3776-ac80-47b4-a3a3-dd21e3e15361','Received',false,0);
INSERT INTO order_status_history(id,order_id,sequence,new_status,occurred_at,reason)
VALUES ('51515151-5151-4151-8151-515151515151','41414141-4141-4141-8141-414141414141',1,'Received',CURRENT_TIMESTAMP,'OrderCreated');
COMMIT;
\q
```

### Iniciar OS e consultar status com contexto local do Gateway

```powershell
$env:ConnectionStrings__DefaultConnection = "Host=127.0.0.1;Port=$env:PGPORT;Database=mecanica_os;Username=mecanica_os_app;Password=os-app-local;SSL Mode=Disable"
$env:Inbox__Enabled = 'false'
$env:Outbox__Enabled = 'false'
Remove-Item Env:Runtime__DatabaseSecretId,Env:Runtime__JwtSecretId,Env:Attendance__BaseUrl,Env:Attendance__ServiceAccountTokenFile,Env:CatalogStock__BaseUrl,Env:CatalogStock__ServiceAccountTokenFile -ErrorAction SilentlyContinue
dotnet restore GerenciamentoMecanicaOS.slnx
dotnet run --project src/GerenciamentoMecanicaOS --no-launch-profile -- --urls http://127.0.0.1:8080
```

As integrações de cadastro/reserva estão ausentes nesse exemplo; o host atende à leitura do status pelo mecânico e às probes, mas abrir/editar uma OS exige dependências válidas. Customer titular ainda precisa ser confirmado em Atendimento. `SSL Mode=Disable` se limita ao PostgreSQL local; RDS usa CA e hostname verificados.

Em outro terminal, confira as probes e simule o contexto do Gateway no host isolado em loopback:

```powershell
Invoke-RestMethod http://127.0.0.1:8080/health/startup
Invoke-RestMethod http://127.0.0.1:8080/health/live
Invoke-RestMethod http://127.0.0.1:8080/health/ready
# Contexto sintetico do Gateway: somente neste host isolado em loopback.
$localHeaders = @{ 'X-Mecanica-User-Id'='d6221a66-8114-4d0b-b088-397b8d0d5393'; 'X-Mecanica-User-Role'='Mechanic' }
Invoke-RestMethod 'http://127.0.0.1:8080/Orders/41414141-4141-4141-8141-414141414141/status' -Headers $localHeaders
```

Esperado: probes com HTTP 200/`Healthy` e status com HTTP 200, `id` da fixture e `status: Received`. Sem o contexto do Gateway, status retorna 401. As probes startup/live verificam processo; ready verifica PostgreSQL/schema/inbox/outbox, sem afirmar disponibilidade de SQS. Encerre o host com `Ctrl+C`.

### Iniciar o Compositor e conferir seus limites

Em terminal separado, mantendo OS em 127.0.0.1:8080, use outro endereço de loopback para conservar a porta física 8080 do contexto de Gateway:

```powershell
Remove-Item Env:Runtime__JwtSecretId -ErrorAction SilentlyContinue
$env:ReadServices__Orders = 'http://127.0.0.1:8080'
$env:ReadServices__Attendance = 'http://127.0.0.1:8082'
$env:ReadServices__CatalogStock = 'http://127.0.0.1:8083'
$env:ReadServices__Payment = 'http://127.0.0.1:8084'
dotnet run --project src/GerenciamentoMecanicaOS.Compositor --no-launch-profile -- --urls http://127.0.0.2:8080
```

As portas 8082–8084 indicam onde disponibilizar fontes locais/simuladas; o comando não as inicia. `/health/startup` e `/health/live` do Compositor retornam 200. `/health/ready` exige configuração de acesso ao serviço OS e HTTP 200 da readiness de OS; não prova acesso aos detalhes internos ou às fontes complementares.

As APIs reais autorizam leituras internas por ServiceAccount/TokenReview. Um JWT Mechanic do usuário não substitui o token de serviço do chamador. Em Kubernetes, configure arquivos absolutos em `ReadServices__ServiceAccountTokens__Orders`, `Attendance`, `CatalogStock` e `Payment`, audiências corretas e CA interna. Em loopback, fontes simuladas podem aceitar chamadas sem esse token; a suíte do Compositor já fornece essas respostas simuladas.

```powershell
Invoke-RestMethod http://127.0.0.2:8080/health/ready
dotnet test tests/GerenciamentoMecanicaOS.Compositor.Tests -c Release --logger 'trx;LogFileName=compositor.trx' --results-directory artifacts/test-results/compositor
```

Para `GET http://127.0.0.2:8080/Orders/41414141-4141-4141-8141-414141414141/details`, sem contexto do Gateway o resultado esperado é 401. Com contexto Mechanic, mas sem acesso interno autorizado à API OS real, o resultado é 503. Os casos de detalhe completo/parcial, paginação, busca e falhas das fontes são verificados pela suíte com HTTP simulado. A aplicação e os testes do Compositor dispensam PostgreSQL próprio e Docker.

### Filas SQS locais e credenciais

[Guia central: iniciar, testar, guardar resultados e encerrar](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/local/saga/README.md). Com Docker Linux iniciado, na raiz de **Infraestrutura**:

```powershell
python local/saga/sqs.py up --include-email --smoke
```

O perfil cria filas vazias em `https://127.0.0.1:9297`, região `us-east-1`, conta local `000000000000`, e grava `.aws-emulator/saga/endpoints.json`. De volta à raiz de **OS**:

```powershell
$env:SAGA_SQS_TEST_MANIFEST = (Resolve-Path ../GerenciamentoMecanicaInfraestrutura/.aws-emulator/saga/endpoints.json).Path
$sagaLocalProfile = Get-Content -Raw $env:SAGA_SQS_TEST_MANIFEST | ConvertFrom-Json
$sagaLocalProfile.endpoint
$sagaLocalProfile.queues.os.queue_url
$sagaLocalProfile.routes.GenerateQuote
$sagaLocalProfile.routes.RepairCompleted
$sagaLocalProfile.routes.SendEmail
dotnet test GerenciamentoMecanicaOS.slnx -c Release --filter TestCategory=AwsEmulator --logger 'trx;LogFileName=os-sqs.trx' --results-directory artifacts/test-results/sqs
```

O manifesto contém `credentials_file`, `config_file` e `ca_bundle` temporários, entrada/DLQ em `queues.os` e destinos em `routes`. Os clientes locais de [SagaInboxTransport](tests/GerenciamentoMecanicaOS.Tests/SagaInboxTransport.cs) e [OutboxPublisherTests](tests/GerenciamentoMecanicaOS.Tests/OutboxPublisherTests.cs) carregam essas credenciais e validam a CA no cliente HTTPS, exercitando os componentes reais de consumo/publicação com banco de teste. Não use credenciais AWS reais nem copie os arquivos temporários para o Git.

`SAGA_SQS_TEST_MANIFEST` é uma configuração **das suítes**, não um carregador automático do host. Os workers do host usam o cliente AWS SDK, nomes de fila e cadeia de credenciais configurados para o runtime; apenas definir a variável de teste e habilitar Inbox/Outbox não conecta esse host ao emulador com sua CA. O caminho local suportado neste guia executa os componentes de produção pelas suítes acima. Uma configuração de host avulso com endpoint/CA do emulador não foi validada nesta rodada.

OS possui entrada `mecanica-<ambiente>-os-inbox` e DLQ `...-dlq` em [Terraform](terraform/sqs.tf), com cinco recebimentos, visibilidade de 60 segundos, retenção de quatro dias e DLQ de 14 dias. No perfil local, o prefixo é `mecanica-local-`. O produtor usa nomes e resolve URLs com `GetQueueUrl`; entrada e DLQ são do consumidor.

| Worker do host em AWS | Configuração |
| --- | --- |
| Consumidor | `Inbox__Enabled=true`, `Inbox__Region`, `Inbox__QueueName`. |
| Publicador | `Outbox__Enabled=true`, `Outbox__Region`, `Outbox__QueueNames__GenerateQuote`, `Outbox__QueueNames__RepairCompleted`, `Outbox__QueueNames__SendEmail`; as três rotas são obrigatórias. |

Inbox e Outbox usam a mesma região. Em EKS a credencial vem de Pod Identity. O envelope de e-mail usa `UPDATE(payload)` concedido pelo SQL; a próxima subida segue database limpo, conforme o Job de inicialização. EmailFunction deve estar publicada antes de OS utilizar a fila operacional. Repetição de transporte/SMTP continua possível.

Execute as suítes de OS/Email/Saga separadamente, sem disputar as filas. Ao terminar, na raiz de Infraestrutura execute `python local/saga/sqs.py down` e remova `SAGA_SQS_TEST_MANIFEST` da sessão. Reiniciar o perfil invalida credenciais/CA e descarta as filas anteriores.

## Contratos da API

### OS

| Operação | Rota e sucesso |
| --- | --- |
| Abrir OS com cliente ativo/veículo vinculado | `POST /Orders`, 201. |
| Consultar status | `GET /Orders/{id}/status`, 200; Mechanic ou Customer titular/ativo. |
| Diagnóstico | `PATCH /Orders/{id}/diagnosis/start`, 204; `/diagnosis/complete`, 202 `WaitingForQuote`. |
| Alterar levantamento | `POST`/`PATCH /Orders/{id}/services` ou `/materials`; inclusão 200, remoção 204. |
| Executar/concluir reparo | `PATCH /Orders/{id}/execution/start` ou `/execution/complete`, 204. |
| Entregar | `PATCH /Orders/{id}/delivery`, 204, após confirmação financeira. |

[Contrato interno de OS](contracts/http/v1/orders.openapi.yaml) descreve detalhe, fila operacional, busca por veículo e consultas de titularidade/estado financeiro, com autorização específica. O Compositor usa `GET /internal/orders/operational` e `GET /internal/orders?vehicleId=...`, cujas páginas retornam `items`, `page`, `page_size`, `total_count`; resolve placas com `POST /internal/vehicles/lookup` de Atendimento.

O contrato público de OS e o do Compositor são gerados separadamente a partir de [seus projetos](GerenciamentoMecanicaOS.slnx), excluindo `/internal/*` e `/health/*`. Com os hosts encerrados e a configuração local correspondente disponível:

```powershell
$osOpenApi = Join-Path (Get-Location) 'artifacts/openapi/os'
$compositorOpenApi = Join-Path (Get-Location) 'artifacts/openapi/compositor'
dotnet build src/GerenciamentoMecanicaOS/GerenciamentoMecanicaOS.csproj -c Release -p:OpenApiGenerateDocuments=true "-p:OpenApiDocumentsDirectory=$osOpenApi"
dotnet build src/GerenciamentoMecanicaOS.Compositor/GerenciamentoMecanicaOS.Compositor.csproj -c Release -p:OpenApiGenerateDocuments=true "-p:OpenApiDocumentsDirectory=$compositorOpenApi"
```

Saída: `openapi.json` em cada diretório, OpenAPI 3.0. A CI publica os dois componentes em `openapi-<sha>`; a release deve preservar os contratos da versão entregue. [Schemas/exemplos SQS v1](contracts/sqs/README.md) identificam as mensagens por produtor/consumidor. Postman central e Swagger de release continuam pendentes das REQ-11-09/REQ-11-10; não há link fictício de publicação aqui.

## Build e deploy

| Unidade | Imagem, manifestos e pipelines |
| --- | --- |
| OS | [Dockerfile](Dockerfile), [base](deploy/kubernetes/base), [Hom](deploy/kubernetes/overlays/hom), [Prd](deploy/kubernetes/overlays/prd), [Deploy OS](.github/workflows/deploy.yml), [Destroy OS](.github/workflows/destroy.yml). |
| Compositor | [Dockerfile.compositor](Dockerfile.compositor), [base](deploy/kubernetes/compositor/base), [Hom](deploy/kubernetes/compositor/overlays/hom), [Prd](deploy/kubernetes/compositor/overlays/prd), [Deploy Compositor](.github/workflows/deploy-compositor.yml), [Destroy Compositor](.github/workflows/destroy-compositor.yml). |
| CI compartilhada do repositório | [ci.yml](.github/workflows/ci.yml): valida os dois builds/Dockerfiles, quatro overlays, contratos públicos, testes e cobertura/Sonar por workflow reutilizável fixado em SHA. |

```powershell
dotnet build GerenciamentoMecanicaOS.slnx -c Release
docker build -t mecanica/os:local .
docker build -f Dockerfile.compositor -t mecanica/compositor:local .
kubectl kustomize deploy/kubernetes/overlays/hom
kubectl kustomize deploy/kubernetes/overlays/prd
kubectl kustomize deploy/kubernetes/compositor/overlays/hom
kubectl kustomize deploy/kubernetes/compositor/overlays/prd
```

`develop → hom` e `main → prd`. Cada deploy é manual ou automático quando a variável `DEPLOY_AUTO_HOM`/`DEPLOY_AUTO_PRD` está habilitada. Ambos passam pela fila operacional do repositório, mas usam imagens/namespaces/identidades independentes: `mecanica/os`, namespace/Deployment/ServiceAccount `os`, `AWS_ROLE_ARN`; `mecanica/compositor`, namespace/Deployment/ServiceAccount `compositor`, `COMPOSITOR_AWS_ROLE_ARN`.

O deploy seleciona revisão/CI aprovada e aplica a imagem por digest, verificando Deployment, ReplicaSet e Pods prontos. OS executa Job PostgreSQL com `Init.sql`, `GrantApplicationAccess.sql` e `VerifyReadiness.sql` antes do rollout. O Compositor não tem Job de banco. A disponibilidade das filas/dados deve ser preparada pelo proprietário antes do deploy; os workflows de workload não aplicam automaticamente o Terraform de filas.

OS lê somente a própria credencial `/mecanica/<ambiente>/database/os`; Compositor não lê Secrets nem requer chave JWT. As imagens validam HTTPS interno/RDS conforme suas configurações. A base mantém namespaces, CA/TLS, NetworkPolicies, NLB/listeners/targets e Pod Identity. O ingresso é 8082 → NodePort 30082 → OS/8080 e 8085 → 30085 → Compositor/8080; APIs internas de negócio usam ClusterIP/8443. O Compositor é chamador dessas APIs, sem receptor de negócio 8443.

O [descarte](deploy/DESTROY.md) de OS tem fases `workload` e `resources` (fila/DLQ). O Compositor possui descarte somente de workload. Ambos dependem da remoção do Gateway/VPC Link; os dados exigem os demais consumidores ausentes. O procedimento preserva o namespace da base e a camada persistente conforme a topologia.

## Testes e evidências

### Suíte completa e alternativa sem Docker

Com Docker Linux, PostgreSQL descartável e o SQS local iniciado/manifesto configurado quando necessário:

```powershell
dotnet test GerenciamentoMecanicaOS.slnx -c Release --logger trx --results-directory artifacts/test-results
```

Os testes HTTP substituem dependências de negócio externas e usam PostgreSQL 16.15. `OrdersFlowTests` aceita conexões externas para database vazio/papel app; `OutboxPublisherTests` cria seu próprio PostgreSQL via Testcontainers, mesmo com essas variáveis. Os casos `AwsEmulator` precisam do manifesto. A suíte completa, portanto, requer Docker; testes ignorados não comprovam o transporte.

Para a alternativa local limitada, crie `os_tests` vazio com proprietário `mecanica_os_init`, sem aplicar o schema; a fixture o instala. Use os papéis preparados na seção local:

```powershell
psql -X --username postgres --dbname postgres --set=ON_ERROR_STOP=1 --command 'CREATE DATABASE os_tests OWNER mecanica_os_init;'
if ($LASTEXITCODE -ne 0) { throw 'Falha ao criar o database vazio dos testes.' }
$env:OS_TEST_DB_CONNECTION = "Host=127.0.0.1;Port=$env:PGPORT;Database=os_tests;Username=mecanica_os_init;Password=os-init-local"
$env:OS_TEST_APP_DB_CONNECTION = "Host=127.0.0.1;Port=$env:PGPORT;Database=os_tests;Username=mecanica_os_app;Password=os-app-local"
dotnet test tests/GerenciamentoMecanicaOS.Tests -c Release --filter 'FullyQualifiedName!~OutboxPublisherTests&TestCategory!=AwsEmulator' --logger 'trx;LogFileName=os-local.trx' --results-directory artifacts/test-results/os-local
dotnet test tests/GerenciamentoMecanicaOS.Compositor.Tests -c Release --logger 'trx;LogFileName=compositor.trx' --results-directory artifacts/test-results/compositor
```

O primeiro comando exclui explicitamente a classe dependente de Docker e a categoria SQS; não representa a suíte completa. A suíte do Compositor usa HTTP simulado e é executada integralmente. Repita a rodada de OS somente com outro database de testes vazio. Retire as duas variáveis `OS_TEST_*` para voltar ao padrão Testcontainers.

### Cobertura, recuperação e versão entregue

O mínimo é **80% das linhas de produção de OS**. [coverage.config.xml](coverage.config.xml) mede `GerenciamentoMecanicaOS.dll`; [coverage.sonar.config.xml](coverage.sonar.config.xml) mede separadamente o Compositor para análise complementar. Filtros excluem assemblies de teste/dependências e código marcado como gerado. Com `dotnet-coverage` disponível e as dependências da suíte completa preparadas:

```powershell
dotnet build GerenciamentoMecanicaOS.slnx -c Release
dotnet-coverage collect "dotnet test GerenciamentoMecanicaOS.slnx -c Release --no-build --no-restore --logger trx --results-directory artifacts/test-results" --settings coverage.config.xml --output artifacts/coverage/OS.cobertura.xml --output-format cobertura
```

Uma coleta parcial precisa registrar os filtros e não substitui a cobertura da suíte exigida para a entrega. O Compositor não entra no denominador do relatório principal de OS.

Para retomar uma mensagem `FAILED`, com a conexão do papel app configurada, use seu UUID original; o comando só reagenda o mesmo registro:

```powershell
$messageId = 'UUID-DA-MENSAGEM-FAILED'
dotnet run --project src/GerenciamentoMecanicaOS --no-launch-profile -- --resume-outbox $messageId
```

Em AWS o comando usa a mesma referência de Secret de banco do Deployment e dispensa leitura do JWT. Não recrie `message_id` nem substitua uma compensação por novo evento. [Operação da Saga](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/operations/saga-recovery.md).

[Registro da verificação local da REQ-11-03](docs/evidencias/req-11-03-verificacao-local.md) reúne os resultados e o escopo efetivamente executado. Os artefatos completos ficam em `artifacts/req-11-03/`, ignorados pelo Git.

A revalidação da solução completa com Docker/PostgreSQL 16.15 e SQS local, sem filtro de testes, aprovou **121 testes de OS e 55 do Compositor, zero falhos e zero ignorados**. Coberturas separadas: **85,82% de OS** (1.198/1.396 linhas) e **94,57% do Compositor** (488/516). Inclui outbox, consumidor, compensação e notificação operacional SQS; relatórios em `artifacts/req-11-03/docker-20261215/`.

| Evidência da versão entregue | Estado |
| --- | --- |
| Release/tag/commit integrado | Release definitiva pendente. A revisão implantada em Hom está identificada abaixo. |
| Cobertura/resultado de testes preservados | [Relatório da CI em Hom](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/50666649238/artifacts/17381809832) conferido. Preservação na release definitiva pendente. |
| OpenAPI de OS e do Compositor | [Contratos da revisão testada](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/50666649238/artifacts/17382700745) conferidos, com SHA-256 igual ao da definição de Hom. Vínculo à release definitiva pendente. |
| Deploy de OS e do Compositor | Deploy e rollout de [OS](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/50826921951/attempts/1) e [Compositor](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/50836637445/attempts/1) confirmados em Hom. SHA e digest detalhados abaixo. |
| Integração SQS/ambiente | Suítes locais aprovadas. Em Hom, [BDD integrado](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/actions/runs/50944499614) e fluxo distribuído conferidos. Permanecem os aceites gerais de identidade e ciclo do ambiente. |
| Postman e Swagger centrais | [Coleção nativa e lock do candidato](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/tree/0f52191e1b588bad1dd8178ad263c22d4039bada/postman) e [Swagger público](https://pknfelps.github.io/GerenciamentoMecanicaInfraestrutura/) disponíveis. Candidato fase4-2026-12-27-rc1 com 43 operações; o aceite integrado anterior e as revisões de Hom abaixo permanecem históricos. Vínculo à release final pendente. |

### Evidências da revisão implantada em Hom (21/12/2026)

Revisão integrada [`fa754d53c602e3018ca93c73b524b83e0cc3c108`](https://github.com/pknfelps/GerenciamentoMecanicaOS/commit/fa754d53c602e3018ca93c73b524b83e0cc3c108) e revisão testada `48ed6d3a325c6d02ddd794edd4aea97b5f2cdb76`. A [CI do PR #18](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/50666649238/attempts/1) foi aprovada com Quality Gate, build, testes, manifestos e publicação do OpenAPI. Os registros originais de deploy correspondem aos SHAs e digests dos workloads conferidos em Hom em 22/12/2026.

| Componente | Testes aprovados | Cobertura de linhas |
| --- | ---: | ---: |
| OS | 159, zero falhos/ignorados | 1617/1828 (88,46%) |
| Compositor | 65, zero falhos/ignorados | 703/802 (87,66%) |

A cobertura principal da CI é a de OS (Cobertura). A do Compositor foi calculada separadamente pela conversão do XML Visual Studio suplementar com dotnet-coverage 18.8.0. A mesma conversão reproduziu as contagens oficiais de OS. O total da suíte é 224 testes (159 de OS e 65 do Compositor).

- [Artefato de testes e cobertura](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/50666649238/artifacts/17381809832), SHA-256 do ZIP `c2cc5980e4f21792cebf1c021a74d843d394932306abea168dc58aa7d5d05688`.
- [Artefato OpenAPI](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/50666649238/artifacts/17382700745), SHA-256 do ZIP `13876e11a37311d5b42d5f7775ea3aaa29f2a897c86c0a395ea33866480cf34d`. Os documentos OpenAPI 3.0.4 correspondem aos hashes e às rotas avaliadas pelo Gateway.
  - OS: 11 operações, SHA-256 `c2a21203b2eccbc18bf8fe21242406aa5fec415f7294d59a86a925f3af300778`.
  - Compositor: 3 operações, SHA-256 `a1273403b20edc9e91e9124f0a38752277f24402a2d9beb41024bc8989e40717`.
- OS: [registro do deploy](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/50826921951/artifacts/17448523618), imagem `sha256:6d26304a98a58eaa642ceb0e1983846ff68bf7d6747af3f5a60685bf2eeed09e`, rollout verificado e réplica atual pronta (1/1).
- Compositor: [registro do deploy](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/50836637445/artifacts/17451474528), imagem `sha256:f88e61a511c91a950a24abb1ed324f1bd1a81b5fbafbfb40b524629ac855a1ad`, rollout verificado e réplica atual pronta (1/1).

Os artefatos de CI estavam disponíveis na conferência, com retenção até 20/03/2027. Os hashes foram conferidos e as cópias foram preservadas localmente. A vinculação à release definitiva e a preservação nela permanecem pendentes. O Gateway avaliado segue no mesmo deployment.

O [modelo e checklist comuns](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/documentacao/README.md) orienta a revisão. Links de Infraestrutura fixam o commit local conferido e dependem da publicação dessa revisão no GitHub. A tarefa documental permanece em revisão enquanto faltar a evidência da versão entregue.

### Pacote de cobertura conferido — REQ-06-08

SHA efetivamente testado pela CI: `9037a73e8b6a4c864fc74e87925f14650c32eb4f`. Candidato conferido nesta preparação: `9eb04010a1cde7d238f5cb0150100f3c89d40ef2`. São revisões distintas: a comparação Git confirmou igualdade de todos os arquivos de produção, testes, projetos/dependências, filtros e demais entradas rastreadas, com exceção dos caminhos explicitamente fora da coleta listados no manifesto. As diferenças atuais são somente o pin de deploy/validação de acesso da REQ-09-02 e sua documentação; não foi alegada igualdade da árvore Git inteira.

| Componente | Testes aprovados | Linhas Cobertura | Cobertura |
| --- | ---: | ---: | ---: |
| OS | 199 | 1662/1853 | 89.69% |
| Compositor | 87 | 654/753 | 86.85% |

[Relatórios/proveniência](docs/evidencias/req-06-08-cobertura-atual.md) · [Manifesto](docs/evidencias/req-06-08-cobertura-atual.json) · [Artefato original da CI](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/52307176171/artifacts/18055006951). ZIP local `coverage-os-9037a73e8b6a4c864fc74e87925f14650c32eb4f.zip`, SHA-256 `c805afefda0aa6580885782c59551eb2806502a8dfacd04710634a30bce4e538`; anexo na release e URL definitiva pendentes. Validação desta rodada é local sobre relatórios preservados, sem nova execução de testes da aplicação, CI, deploy ou Hom.

Compositor: Cobertura derivado **654/753 (86,85%)**; XML Visual Studio original **758/925 (81,95%)**. Os formatos contam linhas/segmentos de maneira diferente; ambos passam individualmente em 80%. Seus 87 testes já estão nos 286 da solução OS, sem soma duplicada.

### Coleta local histórica — REQ-06-08 (27/12/2026)

Coleta local completa em 27/12/2026 no SHA `ab0ccb7b3987f94c5a08ba3d177b73b3bab5ed4b`, antes desta alteração documental. SDK 10.0.402, dotnet-coverage 18.8.0 e Docker local; sem filtro de testes, sem falhas ou ignorados. Não é evidência de uma nova execução de CI ou deploy de Hom.

| Componente | Testes aprovados | Linhas cobertas / executáveis | Cobertura |
| --- | ---: | ---: | ---: |
| OS | 178 | 1680/1891 | 88.84% |
| Compositor | 66 | 723/825 | 87.64% |

[Relatório e reprodução](docs/evidencias/req-06-08-cobertura-local.md) · [Manifesto do pacote](docs/evidencias/req-06-08-cobertura-local.json). Pacote de revisão `coverage-os-ab0ccb7b3987f94c5a08ba3d177b73b3bab5ed4b.zip`, SHA-256 `85ed44950b3304a7322acec54218fab5acf9052ab9816b05182d20110d34547f`. Publicação/anexo na release correspondente e o link definitivo continuam pendentes.

## Instrumentação dos fluxos HTTP

Verificação local da REQ-10-02: **132 testes de OS e 65 do Compositor aprovados, zero falhos/ignorados; coberturas 87,19% e 94,94%, respectivamente**.

O [guia de observabilidade](docs/observabilidade.md) descreve identidade, configuração OTLP, propagação W3C, sanitização, testes completos e o aceite integrado da próxima subida de Hom. [Evidência da REQ-10-02](docs/evidencias/req-10-02.md).

A REQ-10-03 persiste o contexto W3C junto da outbox e o publica como atributo SQS, preservando-o nas retentativas e na retomada. Cada tentativa tem seu próprio span: [contrato e reprodução](docs/observabilidade.md#contexto-durável-e-publicação-sqs--req-10-03) e [resultados completos/capturas locais](docs/evidencias/req-10-03.md). A correlação do consumo está descrita na seção da REQ-10-04 abaixo; o aceite integrado permanece na próxima subida de Hom.

A REQ-10-05 observa cada transição confirmada da OS, reaproveitando os histogramas de diagnóstico, execução e espera de entrega com os marcos distribuídos. [Contrato, consultas e reprodução](docs/observabilidade-etapas.md) · [Testes completos e evidências](docs/evidencias/req-10-05.md). As métricas usam dimensões agregáveis; IDs técnicos permanecem em logs/traces.


### Sinais de falha, retentativa e compensação

A REQ-10-07 acrescenta resultados operacionais com dimensões fechadas e correlação em logs/traces. Consulte o [contrato dos sinais](docs/observabilidade-falhas.md) e as [evidências locais](docs/evidencias/req-10-07.md). O Collector de e-mail está configurado somente para Hom, conforme autorização do usuário; Prd permanece sem a nova ativação e permissões. Ingestão real continua dependente da próxima subida de Hom, sem deploy nesta tarefa.

### Correlação do consumo SQS — REQ-10-04

Cada mensagem processada gera um span Consumer em Mecanica.Inbox, com nome fixo sqs process. O worker solicita somente o atributo traceparent e usa o contexto W3C válido como pai. Contexto ausente ou inválido inicia um trace novo, isolado da atividade ambiente do polling. O retorno do handler e a confirmação no SQS continuam determinando ACK e retentativa.

O span preserva messaging.message.id com o UUID técnico do SQS, message_id com o identificador do envelope, order_id e o resultado acknowledged/retry/failed/cancelled. Identificadores entram em logs/traces. Baggage, tracestate, atributos livres, conteúdo da mensagem e detalhes de exceção são sanitizados na exportação. As métricas conservam suas dimensões fechadas.

As regressões cobrem o PollOnceAsync, o contexto válido/ausente/inválido, falha no ACK, retentativa, restauração do contexto ambiente e sanitização. A suíte completa usa o perfil SQS local e as dependências Docker documentadas acima. O aceite de correlação no New Relic real permanece para o próximo provisionamento de Hom.


### Vínculos da documentação — REQ-11-11

Na conferência de 27/12/2026, as referências comuns foram corrigidas para um commit publicado de Infraestrutura; o commit anterior retornava 404 no GitHub. A coleção nativa já está integrada e o Swagger público apresenta o candidato fase4-2026-12-27-rc1. A mudança é somente documental, sem novo build/teste/deploy da aplicação. Os relatórios e digests históricos acima continuam associados às revisões efetivamente testadas/implantadas; não comprovam um rollout do código atual. Releases e aceites da versão final permanecem pendentes. [Checklist e auditoria](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/0f52191e1b588bad1dd8178ad263c22d4039bada/docs/documentacao/checklist-artefatos.md).

## Validação manual do isolamento de deploy

O workflow existente oferece `operation: validate-access` para conferir a role real no namespace próprio e a negação nos demais, usando dry-run no servidor. Somente disparo manual em `develop/hom`; o padrão continua `deploy`. [Preparação, ordem de integração e aceite pendente em Hom](docs/evidencias/req-09-02-workflows.md).

## Gates de prontidão da subida

Os contratos da REQ-09-12 distinguem base, dados, aplicações e entrada pública e bloqueiam o avanço diante de dependência incompleta ou de outra revisão. [Alterações deste proprietário, integração e aceite em Hom](docs/evidencias/req-09-12-prontidao.md).

## Coordenação do ciclo de ambiente

A [preparação da REQ-08-10](docs/evidencias/req-08-10-coordenacao.md) integra as entradas proprietárias ao coordenador com revisão congelada e trava global. O aceite integrado fica para o próximo ciclo autorizado de Hom.

## Autenticação por contexto do Gateway — REQ-03-22

O runtime aceita um UUID e um papel reconhecido, únicos, somente no listener HTTP/8080. O ingresso desse listener é restrito ao NLB privado. HTTPS/8443 mantém ServiceAccount/TokenReview e rejeita contexto de usuário. Não há validação local ou leitura do segredo de assinatura JWT nos microsserviços. [Contrato, limites e validações locais](docs/evidencias/req-03-22-contexto-gateway.md). O aceite real depende do próximo deploy autorizado de Hom.

### Anexos do ciclo de entrega — REQ-08-12

[Deploy/CI, SHAs, digests e anexos preparados](docs/evidencias/req-08-12-ciclo-entrega.md) · [Manifesto e publicação pendente](docs/evidencias/req-08-12-ciclo-entrega.json). Evidências históricas de Hom preservadas; links definitivos de release serão preenchidos após autorização/publicação.

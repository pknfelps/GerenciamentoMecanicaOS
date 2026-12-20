# Verificação local de OS e Compositor — REQ-11-03

[README](../../README.md) · [Tarefa no Notion](https://app.notion.com/p/42490f7d0db6811b89f4d863ecb0479e)

Rodada inicial de 15/12/2026 sobre o código `73c3f25d84991bd6be9c5da22e557d6b383ef737`, antes da edição documental desta tarefa. Aplicação, testes, SQL, contratos e workflows permaneceram sem alterações. A revalidação completa com Docker/SQS está registrada ao final; release e deploy da versão entregue continuam pendentes.

## Ambiente e escopo

Windows com SDK .NET 10.0.301 e `dotnet-coverage` 18.8.0. O Docker Linux estava desligado. PostgreSQL 18.3 foi iniciado temporariamente em loopback/porta dinâmica, com papéis init/app e databases separados para host e testes. A referência RDS/Testcontainers continua sendo PostgreSQL 16.15, cuja imagem não foi exercitada nesta rodada.

OS usou banco e JWT locais, workers Inbox/Outbox desabilitados e dependências externas de cadastro/reserva ausentes. A fixture SQL inseriu uma OS `Received` e seu histórico somente para leitura do status, sem abertura pela API, outbox ou avanço real da Saga. O Compositor apontou sua fonte Orders para o host real de OS; as consultas de composição bem-sucedidas e respostas parciais foram exercitadas pelas fontes HTTP simuladas da suíte do Compositor.

Os dois hosts e o PostgreSQL temporário foram encerrados ao final. Nenhum banco existente ou recurso AWS foi usado.

## Resultados observados

| Verificação | Resultado |
| --- | --- |
| Build da solução Release | Aprovado, zero erros e avisos; quatro projetos (OS, Compositor e testes). |
| Testes selecionados de OS | 92 executados/aprovados, zero falhos e ignorados. Filtro `FullyQualifiedName!~OutboxPublisherTests&TestCategory!=AwsEmulator`. |
| Suíte completa do Compositor | 55 executados/aprovados, zero falhos e ignorados; fontes HTTP simuladas. |
| Cobertura parcial de OS | 1.040 de 1.396 linhas de `GerenciamentoMecanicaOS`, **74,50%**. Não é a coleta completa exigida para o mínimo de 80%. |
| Cobertura complementar do Compositor | 488 de 516 linhas de `GerenciamentoMecanicaOS.Compositor`, **94,57%**, pelo filtro `coverage.sonar.config.xml`. Não integra o denominador de OS. |
| Probes de OS | Startup/live/ready: HTTP 200 e `Healthy`. |
| Probes do Compositor | Startup/live/ready: HTTP 200 e `Healthy`, com configuração de identidade e readiness da API OS. |
| Status de OS com Mechanic local | HTTP 200, fixture `41414141-4141-4141-8141-414141414141`, estado `Received`. Sem Bearer, HTTP 401. |
| Detalhe do Compositor sem Bearer | HTTP 401. |
| Detalhe do Compositor com Mechanic, mas sem ServiceAccount autorizada para OS real | HTTP 503 esperado; a readiness pública de OS não substitui o acesso à leitura interna. |
| OpenAPI OS | Geração local OpenAPI 3.0, nove paths públicos. |
| OpenAPI Compositor | Geração local OpenAPI 3.0, três paths públicos. |
| Manifestos | Quatro overlays (OS/Compositor, Hom/Prd) renderizados com `kubectl kustomize`, sem apply. |
| Documentação | Seis seções, 33 referências e 16 blocos PowerShell conferidos; o gerador JWT do exemplo foi executado em memória e os claims locais foram verificados. |

Os dois contratos excluem `/health/*` e `/internal/*`. A autenticação do usuário permaneceu ativa. Tokens/chaves de ambiente real não foram usados nem incluídos no registro.

## Reprodução e arquivos locais

Com `OS_TEST_DB_CONNECTION` apontando para database vazio e `OS_TEST_APP_DB_CONNECTION` para o papel app, os comandos equivalentes de coleta, na raiz do repositório, são:

```powershell
dotnet-coverage collect 'dotnet test tests/GerenciamentoMecanicaOS.Tests -c Release --no-build --no-restore --filter "FullyQualifiedName!~OutboxPublisherTests&TestCategory!=AwsEmulator" --logger trx --results-directory artifacts/req-11-03/os-results' --settings coverage.config.xml --output artifacts/req-11-03/os.cobertura.xml --output-format cobertura
dotnet-coverage collect 'dotnet test tests/GerenciamentoMecanicaOS.Compositor.Tests -c Release --no-build --no-restore --logger trx --results-directory artifacts/req-11-03/compositor-results' --settings coverage.sonar.config.xml --output artifacts/req-11-03/compositor.cobertura.xml --output-format cobertura
```

| Saída local, ignorada pelo Git | Conteúdo |
| --- | --- |
| `artifacts/req-11-03/verification.json` | Versões, código-base, filtros, contagens, chamadas e encerramento dos processos. |
| `artifacts/req-11-03/os-results/*.trx` e `compositor-results/*.trx` | Resultados das duas seleções de teste. |
| `artifacts/req-11-03/os.cobertura.xml` e `compositor.cobertura.xml` | Relatórios distintos de linhas do assembly correspondente. |
| `artifacts/req-11-03/os-tests.log` e `compositor-tests.log` | Comandos/saídas de coleta. |
| `artifacts/req-11-03/openapi/os/openapi.json` | SHA-256 `c2a21203b2eccbc18bf8fe21242406aa5fec415f7294d59a86a925f3af300778`. |
| `artifacts/req-11-03/openapi/compositor/openapi.json` | SHA-256 `a1273403b20edc9e91e9124f0a38752277f24402a2d9beb41024bc8989e40717`. |

O resumo versionado permite rastrear a conferência; os relatórios completos acima são arquivos locais, ainda sem asset de release publicado. Uma nova rodada deve usar database de testes vazio e registrar suas próprias contagens.

## Limites e aceite pendente

`OutboxPublisherTests` cria PostgreSQL via Testcontainers independentemente das variáveis `OS_TEST_*`. Essa classe e os casos `AwsEmulator` foram excluídos explicitamente na rodada nativa acima; não são testes aprovados ou ignorados daquela seleção. A coleta parcial de 74,50% não comprova o aceite ≥ 80%; a execução completa com suas dependências foi realizada na revalidação abaixo.

O README documenta o endpoint/URLs, credenciais/CA temporárias do manifesto e os testes que conectam componentes reais de OS às filas do perfil central. O host não carrega `SAGA_SQS_TEST_MANIFEST` automaticamente. O emulador foi exercitado pelas suítes na revalidação; uma configuração de host avulso com sua CA continua fora do percurso verificado.

A tarefa permanece em revisão: faltam as evidências preservadas da release (cobertura e dois OpenAPI) e os registros de deploy separados de OS e Compositor em Hom, com SHA/digest/ambiente/execução/rollout. A suíte completa local foi aprovada conforme abaixo. Postman/Swagger seguem REQ-11-09/REQ-11-10. Não houve push, PR, acompanhamento de CI, publicação ou operação no ambiente AWS.

## Revalidação completa com Docker e SQS — 15/12/2026

Código verificado: `5e4a71e19230569c3a16c9f1ece24c832dca9dc7`. Docker engine 29.6.1, PostgreSQL **16.15** via Testcontainers, sem conexões externas de teste, e perfil SQS central recriado com `--include-email`, com filas vazias após o encerramento da rodada de Catálogo. Credenciais/CA temporárias carregadas pelas suítes com validação TLS mantida; nenhum consumidor concorrente.

| Verificação completa | Resultado |
| --- | --- |
| OS, sem filtro de testes | **121 aprovados, zero falhos e zero ignorados**. |
| Compositor, sem filtro de testes | **55 aprovados, zero falhos e zero ignorados**. |
| Cobertura OS | **1.198/1.396 linhas, 85,82%**. |
| Cobertura Compositor | **488/516 linhas, 94,57%**, separada do denominador de OS. |

A solução completa executou as duas suítes e incluiu outbox, consumidor, compensação, repetição, DLQ/redrive e notificação operacional SQS de OS. Aplicação, SQL e testes não precisaram de correção. O Compositor usa fontes HTTP simuladas e não consome SQS. Seus 55 casos também foram executados na coleta específica com o filtro `coverage.sonar.config.xml`; essa repetição não aumenta a contagem de 176 casos da solução.

A coleta da solução usou uma cópia local equivalente a `coverage.config.xml`, incluindo somente o assembly OS; a do Compositor usou seu filtro versionado próprio. Os comandos equivalentes, na raiz de OS com o perfil central já iniciado, são:

```powershell
Remove-Item Env:OS_TEST_DB_CONNECTION,Env:OS_TEST_APP_DB_CONNECTION -ErrorAction SilentlyContinue
$env:SAGA_SQS_TEST_MANIFEST = (Resolve-Path ../GerenciamentoMecanicaInfraestrutura/.aws-emulator/saga/endpoints.json).Path
dotnet-coverage collect 'dotnet test GerenciamentoMecanicaOS.slnx -c Release --logger trx --results-directory artifacts/req-11-03/docker-20261215/test-results' --settings coverage.config.xml --output artifacts/req-11-03/docker-20261215/os-compositor.cobertura.xml --output-format cobertura
dotnet-coverage collect 'dotnet test tests/GerenciamentoMecanicaOS.Compositor.Tests -c Release --no-build --no-restore --logger trx --results-directory artifacts/req-11-03/docker-20261215/compositor-results' --settings coverage.sonar.config.xml --output artifacts/req-11-03/docker-20261215/compositor.cobertura.xml --output-format cobertura
```

Apesar do nome do arquivo `os-compositor.cobertura.xml`, ele contém somente OS. `compositor.cobertura.xml` contém somente o Compositor; os mínimos são avaliados separadamente. TRX da solução em `test-results/`, coleta adicional em `compositor-results/`, logs, filtros e `verification-docker.json` em `artifacts/req-11-03/docker-20261215/`, ignorados pelo Git e separados da rodada nativa.

Imagem PostgreSQL: `postgres@sha256:ca0bd484cb98bf4b24eb1010e73fb3fcbd6714d240fbc1a10eea5b7dbecb641d`. Imagem local do AWS Emulator reconstruída para OS: `sha256:f8207f2195e56b27d1eea549209ed9b686efa3c4299c2caa33f1250e888ef8af`, Infraestrutura `89ac6be7aa8e2ab5b0879ac2eb2869c9be5e7532`. Logs de preparo/encerramento em `Infraestrutura/artifacts/validacao-docker-20261215/`. Os bancos foram encerrados pelo Testcontainers; o perfil SQS foi encerrado por `python local/saga/sqs.py down`, sem containers ativos ou manifesto remanescente ao final.

Os aceites locais da suíte completa, cobertura ≥ 80% e integração dos componentes com SQS estão atendidos. Este resultado não comprova deploy, identidade/ingresso AWS ou artefatos da release entregue.

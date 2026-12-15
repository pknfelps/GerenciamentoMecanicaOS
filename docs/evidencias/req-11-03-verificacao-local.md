# Verificação local de OS e Compositor — REQ-11-03

[README](../../README.md) · [Tarefa no Notion](https://app.notion.com/p/42490f7d0db6811b89f4d863ecb0479e)

Rodada de 15/12/2026 sobre o código `73c3f25d84991bd6be9c5da22e557d6b383ef737`, antes da edição documental desta tarefa. Aplicação, testes, SQL, contratos e workflows permaneceram sem alterações. Esta é uma verificação local da documentação; release, suíte completa com SQS e deploy da versão entregue continuam pendentes.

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

`OutboxPublisherTests` cria PostgreSQL via Testcontainers independentemente das variáveis `OS_TEST_*`. Essa classe e os casos `AwsEmulator` foram excluídos explicitamente; não são testes aprovados ou ignorados desta rodada. A coleta parcial de 74,50% não reprova nem aprova a cobertura de uma execução completa: o aceite ≥ 80% ainda precisa da coleta exigida com suas dependências.

O README documenta o endpoint/URLs, credenciais/CA temporárias do manifesto e os testes que conectam componentes reais de OS às filas do perfil central. O host não carrega `SAGA_SQS_TEST_MANIFEST` automaticamente. O emulador e uma configuração de host avulso com sua CA não foram exercitados nesta rodada.

A tarefa permanece em revisão: faltam a suíte completa SQS/outbox, as evidências preservadas da release (cobertura e dois OpenAPI) e os registros de deploy separados de OS e Compositor em Hom, com SHA/digest/ambiente/execução/rollout. Postman/Swagger seguem REQ-11-09/REQ-11-10. Não houve push, PR, acompanhamento de CI, publicação ou operação no ambiente AWS.

# REQ-06-08 — Cobertura local atual de OS

Repositório `pknfelps/GerenciamentoMecanicaOS`. SHA efetivamente testado `ab0ccb7b3987f94c5a08ba3d177b73b3bab5ed4b`; árvore Git `6378045a0f1036eae943e0e2a788d79a6d14eab8`. Execução iniciada com checkout rastreado limpo. A documentação é posterior à coleta e não troca o SHA associado aos relatórios.

## Resultado padrão

| Componente | Testes aprovados | Linhas cobertas / executáveis | Cobertura |
| --- | ---: | ---: | ---: |
| OS | 178 | 1680/1891 | 88.84% |
| Compositor | 66 | 723/825 | 87.64% |

Todas as contagens TRX são estritas: total = executados = aprovados, falhos/ignorados = zero. O mínimo de 80% foi conferido por contagens inteiras em cada assembly; não foi usada média entre serviços. Cobertura padrão segue o filtro de assembly da CI, excluindo testes/dependências e GeneratedCode. Plataforma desta execução: Windows x64, SDK 10.0.402, dotnet-coverage 18.8.0, runtime do coletor .NET 8.0.28.

A solução executou os dois projetos completos (244 testes). Uma coleta adicional repetiu os 66 testes do Compositor usando somente seu filtro, para gerar seus XMLs individuais. Não some essas execuções repetidas como testes únicos e não acrescente linhas do Compositor ao denominador de OS.

## Pacote preparado

`coverage-os-ab0ccb7b3987f94c5a08ba3d177b73b3bab5ed4b.zip` — 213718 bytes, SHA-256 `85ed44950b3304a7322acec54218fab5acf9052ab9816b05182d20110d34547f`. Cópia local em `artifacts/req-06-08/release-assets/`, ignorada pelo Git; os pacotes dos quatro repositórios também estão reunidos em Infraestrutura. Nenhuma URL de download de release foi inventada.

O ZIP contém Cobertura, XML Visual Studio, configuração do filtro, TRX completos, resumo, proveniência e SHA256SUMS. Os XMLs/TRX preservam os bytes da coleta. Credenciais/CA do emulador, logs brutos e sessão AWS não foram incluídos. ZIP e cada hash interno foram conferidos após a geração.

## Reproduzir a coleta padrão

Use o SHA indicado, sem alterações de produção, e as dependências descritas no README. Para OS, Catálogo e Pagamento, inicie o perfil SQS conforme o guia de Infraestrutura; execute uma suíte por vez e recrie as filas entre suítes. O PostgreSQL/DynamoDB necessário é descartável via Docker. Não use conexões ou dados de ambientes reais.

```powershell
dotnet restore GerenciamentoMecanicaOS.slnx
dotnet build GerenciamentoMecanicaOS.slnx -c Release --no-restore
dotnet-coverage collect --settings coverage.config.xml --output artifacts/coverage/tests.coverage --output-format coverage -- dotnet test GerenciamentoMecanicaOS.slnx -c Release --no-build --no-restore --logger trx --results-directory artifacts/coverage/test-results
dotnet-coverage merge artifacts/coverage/tests.coverage --output artifacts/coverage/cobertura.xml --output-format cobertura
dotnet-coverage merge artifacts/coverage/tests.coverage --output artifacts/coverage/visual-studio.xml --output-format xml
```

Prepare o diretório e instale o coletor 18.8.0 antes desses comandos. O pacote preserva o filtro efetivamente usado. Em OS, repita para `tests/GerenciamentoMecanicaOS.Compositor.Tests/GerenciamentoMecanicaOS.Compositor.Tests.csproj` com `coverage.sonar.config.xml`, em diretório separado. Em Pagamento, o perfil suplementar acrescenta as duas propriedades MSBuild no restore/build/test, também em outra saída.

## Limites e publicação pendente

Esta é evidência local das revisões atuais, separada da rodada histórica de Hom documentada no README. Os arquivos de produção são iguais aos das fontes do candidato OpenAPI; o diff entre a fonte do contrato e o SHA testado desta coleta contém somente README.md. Isso não comprova um novo rollout.

Nenhuma release/tag foi criada e nenhum artefato foi enviado ao GitHub. Para o aceite final da REQ-06-08, escolha a versão correspondente, anexe este ZIP/sidecar e conserve o SHA testado e a origem local nos metadados. Em seguida, atualize o README com a URL existente da release. Não apresente estes relatórios como execução de GitHub Actions ou evidência de deploy.

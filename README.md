# OS

Ciclo operacional das ordens de serviço e compositor de leitura da oficina. A solução GerenciamentoMecanicaOS.slnx contém a base executável .NET 10 da Fase 4.

O serviço mantém o ciclo técnico da ordem. O compositor possui um projeto executável separado na mesma solução.
## Projetos

- `src/GerenciamentoMecanicaOS` — Ciclo operacional das ordens de serviço e compositor de leitura da oficina.
- `src/GerenciamentoMecanicaOS.Compositor` — Composição dos detalhes da OS para a consulta do mecânico.

## Build e execução local

Com o SDK do .NET 10 instalado, compile a solução a partir da raiz do repositório.

```bash
dotnet build GerenciamentoMecanicaOS.slnx -c Release
```

Execute o serviço e consulte `GET /health/live` para conferir se o processo está rodando.

```bash
dotnet run --project src/GerenciamentoMecanicaOS --no-launch-profile -- --urls http://127.0.0.1:8080
```

O compositor pode rodar em outro terminal com uma porta própria.

```bash
dotnet run --project src/GerenciamentoMecanicaOS.Compositor --no-launch-profile -- --urls http://127.0.0.1:8081
```

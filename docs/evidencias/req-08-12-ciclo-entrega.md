# REQ-08-12 — Evidências de entrega de OS e Compositor

[Manifesto local](req-08-12-ciclo-entrega.json) · [Cobertura e proveniência](req-06-08-cobertura-atual.md) · [Relatório central base integrado](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/1dabf4a84b22e2a8fd51d4f70bc10448e08fdc01/docs/evidencias/req-06-08.md). [Relatório final do ciclo por commit](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/blob/152c4faa58f69d7be21559b6a168848a7f6d51fc/docs/evidencias/req-08-12.md). O commit está preparado localmente; o link ficará acessível após push e deve ser integrado antes da publicação.

## Deploy efetivamente avaliado em Hom

| Componente | Commit implantado | Digest | Deployment / execução |
| --- | --- | --- | --- |
| os | `920ca2ba2e04214ce8f276d22bf3142d618ec4d0` | `sha256:4b6b37de23bcd0cc124fa6f8cc63d9e97ff0767974f3df0653f1b5ed8324d3a5` | [os/os](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/52364018830/attempts/1) |
| compositor | `920ca2ba2e04214ce8f276d22bf3142d618ec4d0` | `sha256:53b1d0b474bd0e6f7341ea1a76433e0ed8836478b9164f84c0a150b7e76ddab0` | [compositor/compositor](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/52366271041/attempts/1) |

O manifesto registra os links reais de CI, commit testado e artefato de cobertura do recibo de cada deploy. O pacote de cobertura separado usa a fonte já conferida na REQ-06-08: `9037a73e8b6a4c864fc74e87925f14650c32eb4f`. Em Pagamento a CI citada pelo último deploy é posterior à CI preservada no pacote de cobertura; os dois SHAs e as métricas permanecem separados. Não se declara que são a mesma execução.

BDD integrado [52976524093](https://github.com/pknfelps/GerenciamentoMecanicaInfraestrutura/actions/runs/52976524093): **2/2 aprovados**, com Mercado Pago simulado. Pagamento foi restaurado para Staging ao final; sua revisão de Deployment mudou de 3 para 4, mantendo a imagem do rollout. O ambiente foi descartado posteriormente. Estes são resultados anteriores, sem nova execução ou cobrança nesta preparação.

Candidato integrado antes desta alteração documental: `e6289805e0598a7c4f2b75574b4c1b0a69d921c8`. Os inputs de cobertura continuam equivalentes; as diferenças adicionais desde o candidato da REQ-06-08 são README/docs, listadas no manifesto. O SHA da futura tag permanece **a selecionar**, sem confundir candidato com revisão implantada. Nova validação remota que exigisse subir Hom está formalmente dispensada pelo usuário; testes locais por alteração de código continuam pertinentes.

## Anexos locais e publicação

| Arquivo | SHA-256 | Diretório |
| --- | --- | --- |
| `evidence-os-hom-2026-12-31.zip` | `7661765808e684df60c816c645261f9aa1cfb7507cf3ed8a1804206dfeaa95c9` | `artifacts/req-08-12/release-assets/` |
| `coverage-os-9037a73e8b6a4c864fc74e87925f14650c32eb4f.zip` | `c805afefda0aa6580885782c59551eb2806502a8dfacd04710634a30bce4e538` | `artifacts/req-06-08/release-assets/` |

Cópias locais no proprietário e em Infraestrutura; cada ZIP tem sidecar `.sha256`. Binários ignorados pelo Git. O pacote de entrega conserva recibos originais de deploy com hashes/origem; o de cobertura conserva os relatórios/TRXs e sua proveniência. As URLs de Actions são históricas e os artefatos podem expirar; os ZIPs locais preservam seus bytes.

Próxima etapa: integrar documentação, aprovar versão/SHAs, criar tags/releases **somente quando autorizado**, anexar os dois ZIPs e sidecars e preencher URLs reais no manifesto/README. Release e downloads estão `null`; não há link fictício nem publicação realizada. O relatório e anexo centrais de Infraestrutura devem ser vinculados pela URL imutável da publicação. O README aponta para esta preparação enquanto isso.

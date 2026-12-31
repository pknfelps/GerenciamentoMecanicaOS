# REQ-06-08 — Cobertura preservada de OS

SHA efetivamente testado pela CI: `9037a73e8b6a4c864fc74e87925f14650c32eb4f`. Candidato conferido nesta preparação: `9eb04010a1cde7d238f5cb0150100f3c89d40ef2`. São revisões distintas: a comparação Git confirmou igualdade de todos os arquivos de produção, testes, projetos/dependências, filtros e demais entradas rastreadas, com exceção dos caminhos explicitamente fora da coleta listados no manifesto. As diferenças atuais são somente o pin de deploy/validação de acesso da REQ-09-02 e sua documentação; não foi alegada igualdade da árvore Git inteira.

## Resultados individuais

| Componente | Testes aprovados | Linhas Cobertura | Cobertura |
| --- | ---: | ---: | ---: |
| OS | 199 | 1662/1853 | 89.69% |
| Compositor | 87 | 654/753 | 86.85% |

Todos os contadores TRX das suítes preservadas têm total = executados = aprovados, zero falhos/ignorados. O limite é conferido por inteiros: linhas cobertas × 5 ≥ executáveis × 4. Não há média entre serviços.

A solução CI executou **286 testes: 199 OS + 87 Compositor**. O pacote mantém `standard/sonar-visual-studio.xml` integral e deriva `compositor/visual-studio.xml` escolhendo somente o módulo Compositor, sem alterar seus dados. dotnet-coverage 18.8.0 converteu esse módulo para Cobertura individual. O Cobertura derivado informa 654/753 (86,85%); o nativo informa 758 cobertas, 67 parciais e 100 não cobertas, 758/925 (81,95%). São métricas de formatos distintos, ambas acima do mínimo. Não apresentar a derivação como nova coleta ou somar testes repetidos.

## Fonte e integridade

[CI/artefato original](https://github.com/pknfelps/GerenciamentoMecanicaOS/actions/runs/52307176171/artifacts/18055006951), run `52307176171`, tentativa 1, artifact ID `18055006951`, arquivo `coverage-9037a73e8b6a4c864fc74e87925f14650c32eb4f`. SHA-256 do ZIP original `e368503eed43fac1ce5d0dd24c40f0940d470a0e88eb0fbb81db7325c152a28e`. Arquivo já preservado na auditoria anterior e revalidado localmente; nenhuma CI foi consultada/acompanhada ou disparada nesta preparação.

O novo pacote conserva o ZIP original em `source-artifact/coverage.zip` e os XMLs/TRX/resumo padrão byte a byte. Acrescenta filtro versionado correspondente, prova dos inputs Git e proveniência distinta de teste/candidato. `SHA256SUMS` cobre todos os arquivos. Os pacotes de 27/12 e os registros `req-06-08-cobertura-local.md/json` permanecem históricos e intactos. Perfis suplementares antigos não foram apresentados como teste atual; este pacote usa a suíte padrão da CI e, em OS, seu complemento original do Compositor.

## Pacote preparado

`coverage-os-9037a73e8b6a4c864fc74e87925f14650c32eb4f.zip` — 521002 bytes, SHA-256 `c805afefda0aa6580885782c59551eb2806502a8dfacd04710634a30bce4e538`. Cópias em `artifacts/req-06-08/release-assets/` deste serviço e de Infraestrutura, ignoradas pelo Git. Nenhuma URL de release inexistente foi criada.

## Limites e próximos passos

Não houve nova execução de aplicação/CI, publicação, tag/release, cobrança ou alteração de Hom. A conferência local compreende hashes/ZIPs, TRX estritos, assemblies, mínimo individual, derivação Compositor, equivalência dos inputs e testes do verificador. Os relatórios são de execução anterior já aprovada; a documentação posterior não muda o SHA testado. Mudanças futuras nos inputs da cobertura exigem reavaliar/recolher localmente; a nova prova remota fica dispensada conforme orientação do usuário.

Revisar/integrar a documentação, aprovar a seleção final e só depois anexar os ZIPs/sidecars às releases quando autorizado. Confirmar URLs existentes no README antes de encerrar os critérios de publicação. Não é necessário subir Hom para este fechamento.

## Verificações locais desta atualização

**16 testes aprovados**, zero falhos/ignorados: dez cenários de integridade dos pacotes e seis testes do verificador de cobertura. Os negativos rejeitaram hashes/bytes alterados, SHA divergente, mistura de assembly, caminho de escape, alteração do manifesto de inputs, falha/ignorados no TRX e cobertura nativa insuficiente. Conferidos 149 caminhos relativos, cópias dos quatro pacotes nos proprietários, determinismo para as mesmas entradas e preservação byte a byte dos quatro ZIPs históricos e snapshots centrais. Os XMLs/TRX originais da CI não foram reescritos. `git diff --check` aprovado; alterações restritas a Markdown/JSON. Docker respondeu, mas não foi necessária nova suíte/container: os relatórios existentes já aprovados têm inputs correspondentes, e esta mudança é documental/empacotamento.

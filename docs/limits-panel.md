# Painel de limites e somatório

`GET /api/v1/organization/time-control/limits-panel?type=clt|pj&from=AAAA-MM-DD&to=AAAA-MM-DD`
retorna pessoas ativas da organização autorizada e o bloco obrigatório `summary` da mesma seleção.
As datas são inclusivas, limitadas a 366 dias, sem futuro. Não há agregação por times.
O detalhe continua em `GET .../limits-panel/{personId}/days?from&to`.

## Contrato do somatório

Todos os campos de `LimitsPanelSummaryResponse` estão presentes; os cinco totais podem ser nulos.

| Campos | Conteúdo |
|---|---|
| `mondaySeconds`, `vrSeconds` | Soma das horas conhecidas de cada fonte; VR é nulo para PJ. |
| `metaSeconds` | Soma da base diária PJ fornecida pelo motor; nulo para CLT. |
| `deltaSeconds` | Soma das diferenças diárias comparáveis, Monday menos VR ou meta. |
| `absoluteDivergenceSeconds` | Soma dos módulos dessas diferenças diárias. |
| `personDays` | Dias de cada pessoa retornados pelo motor, excluídas as folgas CLT. |
| `mondayDays`, `vrDays`, `metaDays` | Pessoa-dias com valor conhecido em cada fonte ou meta. VR tem zero dias para PJ; meta tem zero dias para CLT. |
| `comparableDays` | Pessoa-dias com `counted: true` e diferença válida. |
| `nonComparableDays` | `personDays − comparableDays`. |
| `aboveToleranceDays` | Dias comparáveis com a ocorrência diária `above_tolerance`. |

Saldo e divergência ficam nulos quando não há comparação válida. Zero só é devolvido quando
o motor conhece o valor: por exemplo, PJ sem lançamento em dia encerrado permanece `dia_morto`, com Monday zero
e meta diária. Hoje vazio, CLT ou PJ, fica `incomplete` parcial e não comparável, sem base/meta ou delta,
mesmo com VR zero e sem batidas; horas conhecidas das fontes continuam disponíveis separadamente.
Saldo zero pode coexistir com divergência positiva. Ausência de dados não prova
folga nem zero horas; cobertura individual VR e os estados do motor mantêm essa distinção.

## Coerência com a tabela

`LimitsPanelService.ReadAsync` carrega registros, calendário, cobertura VR e justificativas no
mesmo snapshot PostgreSQL. Para cada pessoa, aplica `EffectiveRecords` e chama uma única vez
`TimeAnalysisEngine.SummarizeImportedDays`. A tabela usa `Aggregate` sobre esses dias e o
somatório usa `TimeAnalysisEngine.SummarizeSelection` sobre os mesmos objetos, sem outra
consulta, corte, tolerância ou interpretação das fontes. Justificativas vigentes entram nos dois.

O saldo, os dias comparáveis e os dias acima da tolerância coincidem com a soma das linhas da
tabela; a divergência absoluta coincide com a soma dos módulos dos deltas diários contados.
As horas conhecidas por fonte também incluem dias em que a outra fonte não permite comparação,
como no painel antigo. Por isso podem superar o total da coluna Monday/VR da tabela, que soma
somente dias contados. As duas fontes podem ter dados de dias diferentes.

Fins de semana, feriados contáveis e folga seguem o calendário e a classificação vigentes do
motor. Este acréscimo não altera metas, tolerâncias, percentuais nem regras semanais PJ.
Hoje mantém o estado parcial e o corte do painel. Busca e filtros visuais sobre as linhas não
recalculam o somatório: seu escopo é a aba CLT/PJ e o período enviado à API.

## Compatibilidade e validação

Mudança aditiva de resposta, sem migration. Publicar API e web com os snapshots e tipos
alinhados; a web passa a consumir `summary` sem reconstruir fórmulas. O [OpenAPI atual](openapi-current.json)
é gerado pelo Swagger da aplicação desta branch.

`TimeSelectionSummaryTests` cobre fontes conhecidas sem comparação, compensação de deltas,
ausência de dados, folga, feriado, fim de semana, dia morto PJ e tolerância exata.
`LimitsPanelSummaryTests` valida HTTP, justificativas efetivas, igualdade com o detalhe/tabela
e o contrato obrigatório/nulo. Este último exige PostgreSQL via Testcontainers; execução
bloqueada por acesso ao Docker no sandbox não equivale a integração validada.

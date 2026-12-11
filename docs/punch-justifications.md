# T15 — Meu dia e justificativa de ponto

T31: hoje sem Monday e sem atividade VR é `status: incomplete`, `partial: true`, `counted: false`, sem base/meta nem delta, inclusive com VR explicitamente zero e batidas vazias. PJ hoje sem Monday também é parcial sem comparação; `dia_morto` aplica-se somente após fechar o dia. O resumo semanal não inclui hoje quando ele não é contado. Não há novos campos ou status HTTP.

Cada item de `mondayTasks` em `GET /me/time-control/days` e no detalhe de dia do ADM (`GET /organization/time-control/limits-panel/{personId}/days`) inclui `url`, string opcional/nula do item Monday. Somente URLs absolutas válidas iniciadas por `https://` são expostas; ausência, URL inválida ou outro esquema resultam em `null`. Exemplo: `{"title":"Revisão do projeto","durationSeconds":3600,"startedAt":"2026-12-09T11:00:00Z","endedAt":"2026-12-09T12:00:00Z","running":false,"url":"https://example.monday.com/boards/123/pulses/456"}`. O mesmo campo existe nas tarefas ao vivo do overview diário. É uma adição compatível, sem migration ou mudança no cálculo; consumidores anteriores podem ignorar o campo e os novos devem tolerar sua ausência até a publicação da API.

T23: `week.includesToday` diz se os totais semanais somaram o dia atual; pode ser `false` quando o dia ainda não é contável. O dia de hoje retorna `vrSeconds` parcial calculado das batidas disponíveis, inclusive quando o total oficial VR ainda é nulo. Cada sessão Monday que entra em `mondaySeconds` aparece em `mondayTasks`; timer aberto traz `running: true`, `endedAt: null` e duração até o instante da resposta. O app usa `GET /me/time-control/days`, portanto pode exibir o ponto parcial e distinguir a semana com ou sem hoje. Para o cartão ao vivo da web, `GET /me/time-control/overview?period=daily` agora devolve `mondayTasks` do mesmo snapshot fresco e `cutoff` do total `analysis.days`; o Front deve usar essa lista no cartão Hoje, pois tarefas de `/days` vêm do histórico importado e podem ter outro corte. Totais de snapshot não indicam fechamento das fontes.

Esta entrega está integrada à branch `feature/reestruturacao`; o OpenAPI versionado define os tipos HTTP. Datas e dias úteis seguem São Paulo. O colaborador lê apenas a própria pessoa ativa. O ADM vê pessoas ativas da organização selecionada.

## Rotas

| Rota | Escopo | Resultado |
|---|---|---|
| `GET /api/v1/me/time-control/days?from=2026-12-09&to=2026-12-10` | Colaborador | Até 31 dias inclusivos, hoje por padrão, detalhe Monday/VR e resumo da semana corrente. |
| `POST /api/v1/me/time-control/punch-justifications` | Colaborador CLT | Cria uma batida com `date` e `time` HH:mm. |
| `GET /api/v1/me/time-control/punch-justifications` | Colaborador | Lista própria, com estado e `expiraEm`. |
| `DELETE /api/v1/me/time-control/punch-justifications/{id}` | Autor | Remove somente pendente antes de expirar. |
| `GET /api/v1/organization/time-control/punch-justifications?personId=...&from=...&to=...&state=naoAjustada` | ADM | Estado por pessoa/período, até 366 dias. |

Exemplo fictício de criação: `{"date":"2026-12-09","time":"08:05"}`. O estado de resposta é `pendente`, `ajustada` ou `nao_ajustada` no JSON. O detalhe diário inclui `vr.details` com `time` e `justified`, além de `toleranceSeconds`; o painel inclui `naoAjustadas` por pessoa e no total. `week` no dia pessoal usa o motor T3 para somar dias da semana corrente; PJ expõe `metaSeconds: 144000` como referência semanal de 40h e CLT expõe a soma Monday/VR. `partial` sinaliza semana ainda em andamento.

## Decisões e limites

- A justificativa é uma batida, sem texto e sem aprovação. Somente CLT ativo pode criar, para dia útil contável na janela inclusiva de hoje e seis dias anteriores, máximo quatro por dia e sem horário repetido. Fins de semana e feriados com `contaComoFeriado` ficam fora de `GET /me/time-control/days` e das listas de justificativas; a API rejeita novas justificativas nessas datas. Registros preexistentes permanecem para auditoria.
- Cada pendente conta até `createdAt + 48h` (limite exclusivo). O horário entra em ordem com as batidas reais no cálculo; um conjunto ímpar ou inválido permanece desconhecido, sem inferir entrada/saída. A soma justificada é provisória e não edita o VR.
- Após a janela, uma sincronização VR completa que cubra o dia compara as batidas brutas. Diferença de até 30 minutos inclusive gera `ajustada`; caso contrário gera `naoAjustada` e um único aviso na caixa pessoal. A justificativa deixa de contar imediatamente após as 48h, mesmo antes dessa conferência. Falha ou cobertura incompleta do VR adia o estado final.
- O aviso de não ajustada é publicado pelo mecanismo persistente de notificações da T6, com tipo `punch_justification` e chave única por justificativa. Não é publicado em fim de semana ou feriado que conta; nesses casos o processador o publica no próximo dia útil. Um relatório de contexto acompanha a mensagem; leitura e recebimento continuam separados.
- `atualizadoEm` no detalhe representa o último registro importado lido, ou nulo; não certifica cobertura. A semana pode incluir dias fora do intervalo solicitado. PJ não recebe VR.
- OpenAPI é aditivo. Front web/host nativo precisam alinhar tipos, cliente e allowlist antes da publicação conjunta. Migration `AddPunchJustifications` sucede `RestructureTimeNotificationSchedules` e requer backup validado, janela de aplicação e rollback compatível; voltar a imagem não desfaz o schema.

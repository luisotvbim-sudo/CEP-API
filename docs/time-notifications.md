# Avisos de horas — T6

T23: `panel-preview` e `panel-send` aceitam `faltou_lancar` além de `saldo` e `divergencia`; o primeiro seleciona saldo negativo com dia fora da tolerância. Quando `criterion` é omitido no envio individual, o valor efetivo gravado e devolvido é `divergencia`. Todo novo disparo do painel persiste `panelFrom`/`panelTo` inclusive se nenhum aviso for produzido; registros anteriores conservam os valores disponíveis no relatório do destinatário e podem ter critério nulo. O intervalo de um minuto entre envios da organização retorna 429 `limite_de_envios`, `retryAt` e `Retry-After`; a limitação por conta usa o mesmo código em `panel-send`. Um `requestId` repetido com o mesmo conteúdo continua idempotente. Migration `PersistPanelNoticePeriod` requer backup validado e janela de aplicação antes da API nova; o Front T24 deve consumir os campos e o erro estruturado.

Esta branch integra T2–T6 e não representa produção. O cálculo permanece em `TimeAnalysisEngine`; o tipo CLT/PJ vem do cadastro persistido e as leituras de avisos filtram pessoas ativas. O envio automático nasce desligado em produção; `deploy/local/setup.ps1` o liga no ambiente local descartável.

## Agendas padrão

| Tipo | Dia e hora de São Paulo | Período | Condição |
|---|---|---|---|
| CLT | Segunda a sexta, 10h | Dia útil anterior | Diferença maior que a tolerância ou problema confirmado no registro |
| CLT | Segunda a sexta, 17h | Hoje até 17h | Mesma condição |
| PJ | Segunda, 10h | Segunda a sexta anteriores | Total fora de 40h ± 5h |
| PJ | Sexta, 17h | Semana atual até 17h | Total fora de 40h ± 5h |

Não há agenda em sábado, domingo ou feriado com `countsAsHoliday=true`. A agenda antiga de 11h50 é desativada pela migration `RestructureTimeNotificationSchedules`. Os quatro horários são editáveis; o tipo da agenda define público e período. Relatórios internos podem ser gravados sem aviso. Fonte indisponível e resultado dentro do limite não geram notificação. Mensagens curtas são geradas pela API, com valor e data; o texto de configuração da agenda não substitui a mensagem calculada.

## Painel ADM

`POST /api/v1/organization/time-control/notification-dispatches/panel-preview` e `POST .../panel-send` recebem o mesmo JSON: `requestId` (UUID; obrigatório no envio), `type` (`clt`/`pj`), `from`, `to` (datas inclusivas, até 366 dias, sem futuro), `personId` (UUID para uma pessoa), `criterion` opcional com pessoa (`saldo` ou `divergencia`; sem ele, usa divergência) e obrigatório no lote, e `extraText` opcional de até 200 caracteres. O critério individual participa da seleção e da idempotência. `SystemAdmin` informa `organizationId` na query; `OrganizationAdmin` usa a própria organização. A prévia retorna `recipientCount` e `recipients` com `personId`, `userId`, `name`, `message` e `dates`, sem persistir aviso; retorna também `excludedCount` e `excluded` (`personId`, `name`, `reason`). Os motivos são `convite_pendente`, `removido`, `sem_conta`, `dentro_do_indice` e `sem_problema`. Pessoa removida aparece como excluída somente na prévia individual; o lote não a considera. O envio recarrega o histórico e o índice no momento, envia aos elegíveis, retorna HTTP 200 com `dispatchId`, `recipientCount`, `excludedCount` e `excluded`, persiste relatórios e avisos atomicamente e registra inclusive zero destinatários. O cliente não envia lista de destinatários. Repetir `requestId` com o mesmo conteúdo retorna o envio existente; conteúdo diferente dá 409. Aplica-se o intervalo de um minuto entre envios da organização e o limitador por conta.

O painel usa histórico já importado, como o painel de limites; a prévia e o envio não sincronizam Monday/VR. Para `saldo`, a seleção usa o valor absoluto do percentual; para `divergencia`, usa a soma das diferenças diárias absolutas. Pessoas sem índice calculável não entram. Pessoa individual só recebe aviso se houver problema confirmado. O resultado pode mudar entre prévia e envio; `recipientCount` do envio é o número efetivamente gravado na transação. Texto adicional do ADM vai após a frase gerada. Envios manuais também são bloqueados em sábado, domingo ou feriado que conta.

A migration `StorePanelNoticeExclusions` acrescenta `ExcludedJson` aos disparos, com `[]` para registros anteriores. Um replay idempotente devolve os destinatários contados e as exclusões do envio original, mesmo se uma conta for ativada depois. Aplicá-la em produção exige backup validado, janela revisada e rollback compatível; voltar apenas a imagem não remove a coluna.

`GET /api/v1/me/notifications` inclui `affectedDates` para navegação no app e na web. `POST /api/v1/me/notifications/read-all` retorna 204 e marca como lidas apenas as notificações não lidas da conta autenticada. Recebimento e leitura continuam separados. A rota manual anterior permanece para clientes existentes e entrega texto explícito do ADM às pessoas ativas elegíveis. `GET .../preview` anterior mostra apenas a contagem dessas pessoas, sem prévia de texto; T8 deve usar as rotas `panel-*` para avisos de problemas.

## Ajustes T17

`panel-send` retorna `status: completed` junto com `recipientCount`, a quantidade de avisos gravados na transação. Com os mesmos dados no mesmo instante, coincide com `panel-preview.recipientCount`. O envio pelo painel não passa por fila. Na rota manual antiga, HTTP 202 significa `pending`; `recipientCount` começa em zero e reflete avisos efetivos após o worker concluir. A tela deve usar a prévia para mostrar elegíveis enquanto aguarda e o status do histórico para mostrar "Na fila" ou "Concluído".

`GET /api/v1/organization/time-control/notification-dispatches` acrescenta `recipients` a cada item. Cada destinatário notificado traz `personId`, `userId`, `name`, `from`, `to`, `days`, texto final em `message`, e `createdAt`, `deliveredAt` e `readAt` quando aplicáveis. Lista vazia significa que ainda não há avisos gravados ou que o envio não produziu aviso; `recipientCount` mede os avisos efetivos. A autorização organizacional permanece na rota. Leitura não encerra ocorrência.

Feriados com `countsAsHoliday=true` e fins de semana são omitidos do detalhe, resumo e histórico bruto de CLT e PJ. A migration `AddDecember2026BhHoliday` acrescenta 08/12/2026, que faltava no seed da API embora já constasse no simulador. `GET /api/v1/time-control/holidays?from&to` permite leitura autenticada para todos os perfis, com datas inclusivas e até 366 dias; escrita continua administrativa. Aplicar a migration com backup validado e janela revisada antes de publicar a API; rollback de imagem não desfaz o dado.

## T21 — achados da rodada 2

No painel, uma pessoa individual sem problema confirmado retorna `recipientCount: 0` e uma entrada em `excluded`. `saldo` dentro do índice recebe `dentro_do_indice`; ausência de problema para a seleção individual recebe `sem_problema`. O envio usa a mesma seleção da prévia no momento do pedido. O histórico de disparos do painel devolve `panelPersonId`, `panelCriterion`, `panelFrom`, `panelTo` e `recipients` com nome e datas. `panel-send` devolve também `recipientNames`, `criterion`, `from` e `to`, inclusive em replay idempotente. A migration `RecordPanelNoticeContext` persiste a pessoa e o critério; registros anteriores permanecem nulos. O Front precisa regenerar tipos e exibir esses campos no histórico.

Na rota manual anterior (`GET .../preview`, `POST .../notification-dispatches`), a mensagem escrita pelo ADM é um comunicado explícito: toda pessoa ativa e associada no escopo recebe o texto mesmo sem problema na análise. O worker ainda grava a análise e sua qualidade; falha de fonte não converte a mensagem manual em aviso automático. A prévia antiga conta essas mesmas pessoas ativas. Agendas automáticas e o painel continuam exigindo problema confirmado. O Front deve trocar o texto que diz que a prévia manual depende de problema.

Publicação da migration exige backup validado, janela revisada e compatibilidade da API com o schema anterior durante a troca de imagem. Não se afirma entrega no desktop nem cobertura real das fontes com base nos testes locais.

## Publicação

Aplicar a migration explicitamente com backup validado antes da API. A migration preserva horários editados e desativa apenas a agenda padrão antiga de 11h50; o worker ignora agendas `Lunch` antigas. Publicar o Front T8 alinhado ao OpenAPI, inclusive a allowlist nativa. Build/testes locais não comprovam cobertura das fontes, envio automático em produção nem entrega ao desktop.

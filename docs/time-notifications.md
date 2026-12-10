# Avisos de horas — T6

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

`POST /api/v1/organization/time-control/notification-dispatches/panel-preview` e `POST .../panel-send` recebem o mesmo JSON: `requestId` (UUID; obrigatório no envio), `type` (`clt`/`pj`), `from`, `to` (datas inclusivas, até 366 dias, sem futuro), `personId` (UUID para uma pessoa; `null` para todos), `criterion` (`saldo` ou `divergencia` quando `personId=null`) e `extraText` opcional de até 200 caracteres. `SystemAdmin` informa `organizationId` na query; `OrganizationAdmin` usa a própria organização. A prévia retorna `recipientCount` e `recipients` com `personId`, `userId`, `name`, `message` e `dates`, sem persistir aviso. O envio recarrega o histórico e o índice no snapshot do momento, retorna HTTP 200 com `dispatchId` e `recipientCount`, persiste relatórios e avisos atomicamente e registra inclusive zero destinatários. O cliente não envia lista de destinatários. Repetir `requestId` com o mesmo conteúdo retorna o envio existente; conteúdo diferente dá 409. Aplica-se o intervalo de um minuto entre envios da organização e o limitador por conta.

O painel usa histórico já importado, como o painel de limites; a prévia e o envio não sincronizam Monday/VR. Para `saldo`, a seleção usa o valor absoluto do percentual; para `divergencia`, usa a soma das diferenças diárias absolutas. Pessoas sem índice calculável não entram. Pessoa individual só recebe aviso se houver problema confirmado. O resultado pode mudar entre prévia e envio; `recipientCount` do envio é o número efetivamente gravado na transação. Texto adicional do ADM vai após a frase gerada. Envios manuais também são bloqueados em sábado, domingo ou feriado que conta.

`GET /api/v1/me/notifications` inclui `affectedDates` para navegação no app e na web. `POST /api/v1/me/notifications/read-all` retorna 204 e marca como lidas apenas as notificações não lidas da conta autenticada. Recebimento e leitura continuam separados. A rota manual anterior permanece para clientes existentes, mas seu processamento também só cria avisos com problema. `GET .../preview` anterior mostra apenas a contagem de elegíveis, sem prévia de texto; T8 deve usar as rotas `panel-*`.

## Ajustes T17

`panel-send` retorna `status: completed` junto com `recipientCount`, a quantidade de avisos gravados na transação. Com os mesmos dados no mesmo instante, coincide com `panel-preview.recipientCount`. O envio pelo painel não passa por fila. Na rota manual antiga, HTTP 202 significa `pending`; `recipientCount` começa em zero e reflete avisos efetivos após o worker concluir. A tela deve usar a prévia para mostrar elegíveis enquanto aguarda e o status do histórico para mostrar "Na fila" ou "Concluído".

`GET /api/v1/organization/time-control/notification-dispatches` acrescenta `recipients` a cada item. Cada destinatário notificado traz `personId`, `userId`, `name`, `from`, `to`, `days`, texto final em `message`, e `createdAt`, `deliveredAt` e `readAt` quando aplicáveis. Lista vazia significa que ainda não há avisos gravados ou que o envio não produziu aviso; `recipientCount` mede os avisos efetivos. A autorização organizacional permanece na rota. Leitura não encerra ocorrência.

Feriados com `countsAsHoliday=true` e fins de semana são omitidos do detalhe, resumo e histórico bruto de CLT e PJ. A migration `AddDecember2026BhHoliday` acrescenta 08/12/2026, que faltava no seed da API embora já constasse no simulador. `GET /api/v1/time-control/holidays?from&to` permite leitura autenticada para todos os perfis, com datas inclusivas e até 366 dias; escrita continua administrativa. Aplicar a migration com backup validado e janela revisada antes de publicar a API; rollback de imagem não desfaz o dado.

## Publicação

Aplicar a migration explicitamente com backup validado antes da API. A migration preserva horários editados e desativa apenas a agenda padrão antiga de 11h50; o worker ignora agendas `Lunch` antigas. Publicar o Front T8 alinhado ao OpenAPI, inclusive a allowlist nativa. Build/testes locais não comprovam cobertura das fontes, envio automático em produção nem entrega ao desktop.

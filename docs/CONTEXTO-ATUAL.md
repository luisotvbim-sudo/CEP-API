# Contexto atual — CEP-API

Revisão de 10/12/2026 na branch `feature/reestruturacao-t1`. Esta branch ainda não representa produção. A regra aprovada está no [plano de reestruturação](https://github.com/luisotvbim-sudo/CEP-ORQUESTRADOR/blob/main/PLANO-REESTRUTURACAO-2026-12-10.md); T2–T11 continuam fora desta entrega.

CEP Horas mantém autenticação, convites, recuperação de senha, organizações, importação Monday/VR, histórico, análises e notificações. Os perfis organizacionais são ADM (`OrganizationAdmin`) e Colaborador (`User`). O ADM acessa todas as pessoas da própria organização; o Colaborador, somente a pessoa associada à própria conta. `SystemAdmin` conserva seu papel global e deve selecionar organização nas rotas organizacionais. Os grants Revit/ZWCAD e JWKS permanecem.

Times, vínculos, escopo de líder, PIN, liberações de energia e telemetria desktop foram removidos. A migration `RemovePowerAndTeams` apaga as cinco tabelas correspondentes. É necessário backup completo validado antes de aplicá-la em produção; rollback da imagem não restaura esses dados.

As rotas autenticadas `POST /api/v1/me/time-control/power-action-check` e `GET /api/v1/me/time-control/power-action-status` são transitórias para o MSI antigo. Para ações válidas, ambas retornam `decision: "allowed"`, `code: "administrative_override"`, `message: "Controle de energia desativado."`, `analysis: null`, `override: true` e `unlockedUntil` cinco minutos após o relógio do servidor. O formato é exigido pelos clientes antigos; não há PIN, liberação persistida ou consulta às fontes. Retirá-las depende da remoção do MSI antigo em todos os PCs.

O [OpenAPI](openapi-current.json) desta branch define o contrato HTTP. O Front deve alinhar tipos, cliente e allowlist nativa na tarefa T7. Mudança em branch, CI e implantação são estados separados; a homologação em fontes reais e HTTPS exige evidência específica.

## Ambiente local T13

O simulador de `tools/fake-sources/` gera, com semente fixa, 45 pessoas fictícias (38 CLT e 7 PJ), 90 dias úteis anteriores e hoje quando útil. Usa calendário BH versionado, perfis de presença/divergência e 2–6 tarefas Monday por dia. O setup local cria a organização **Conceito Engenharia**, ativa `adm@exemplo.test` pelo Mailpit e associa as CLT por IDs Monday/VR após comparar e-mails dos diretórios. O bloco PJ depende do contrato T2 e aceita HTTP 400 nesta base. A massa e o setup são somente ambiente descartável; não mudam o OpenAPI nem homologam integrações reais. Detalhes e parâmetros de isolamento: [CEP Local](../deploy/local/README.md).

# Contexto atual — CEP-API

Revisão de 10/12/2026 na branch `feature/reestruturacao`, após a integração de T1 e T2. Esta branch ainda não representa produção. A regra aprovada está no [plano de reestruturação](https://github.com/luisotvbim-sudo/CEP-ORQUESTRADOR/blob/main/PLANO-REESTRUTURACAO-2026-12-10.md); T3–T11 continuam fora desta entrega.

CEP Horas mantém autenticação, convites, recuperação de senha, organizações, importação Monday/VR, histórico, análises e notificações. Os perfis organizacionais são ADM (`OrganizationAdmin`) e Colaborador (`User`). O ADM acessa todas as pessoas da própria organização; o Colaborador, somente a pessoa associada à própria conta. `SystemAdmin` conserva seu papel global e deve selecionar organização nas rotas organizacionais. Os grants Revit/ZWCAD e JWKS permanecem.

Times, vínculos, escopo de líder, PIN, liberações de energia e telemetria desktop foram removidos. A migration `RemovePowerAndTeams` apaga as cinco tabelas correspondentes. É necessário backup completo validado antes de aplicá-la em produção; rollback da imagem não restaura esses dados.

As rotas autenticadas `POST /api/v1/me/time-control/power-action-check` e `GET /api/v1/me/time-control/power-action-status` são transitórias para o MSI antigo. Para ações válidas, ambas retornam `decision: "allowed"`, `code: "administrative_override"`, `message: "Controle de energia desativado."`, `analysis: null`, `override: true` e `unlockedUntil` cinco minutos após o relógio do servidor. O formato é exigido pelos clientes antigos; não há PIN, liberação persistida ou consulta às fontes. Retirá-las depende da remoção do MSI antigo em todos os PCs.

O [OpenAPI](openapi-current.json) desta branch define o contrato HTTP. O Front deve alinhar tipos, cliente e allowlist nativa na tarefa T7. Mudança em branch, CI e implantação são estados separados; a homologação em fontes reais e HTTPS exige evidência específica.

## Pessoas, convites e importação (T2)

Cada pessoa tem tipo obrigatório CLT ou PJ e situação ativa ou removida. Convite CLT exige identidades Monday e VR Mais; PJ exige apenas Monday e rejeita VR. O ADM pode alterar o tipo em `PATCH /people/{id}/employment-type` e remover a pessoa de forma idempotente em `DELETE /people/{id}`. A remoção desativa conta e sessões, libera as identidades para nova associação e preserva dados importados. Listas operacionais, relatórios, avisos e sincronização ignoram pessoas removidas; a leitura VR ignora PJ.

A migration `WorkforceEmploymentLifecycle`, posterior a `RemovePowerAndTeams`, converte pessoas existentes para CLT ativas. O contrato detalhado está em [associação e importação](workforce-admin-integration.md). Fórmulas CLT/PJ, calendário e avisos novos pertencem às tarefas seguintes. O Front ainda precisa alinhar tipos, cliente e allowlist antes de publicação conjunta.

Autorização permanece por organização: ADM acessa pessoas ativas da própria organização e Colaborador somente a associação pessoal ativa. A sincronização normal cobre 20 dias inclusivos e a inicial/full administrativa cobre 90 dias. IDs externos identificam pessoas; nome não é identidade. Fontes falham independentemente e o resultado incompleto não comprova ausência de registros.

Migrations de produção exigem backup validado e janela revisada. Rollback da imagem não reverte schema. CI, publicação e homologação das fontes reais devem ser verificados separadamente; health não comprova SHA implantado nem execução dos jobs.
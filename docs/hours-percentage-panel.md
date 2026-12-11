# Painel de Horas: limite de 7%

Aditivo aprovado em 11/12/2026 na [Issue de coordenação #66](https://github.com/luisotvbim-sudo/CEP-ORQUESTRADOR/issues/66). Implementação aditiva sobre a main, sem importar a reestruturação completa da branch Claude. Este documento define o painel; o [resumo por organização/time/pessoa](hours-summary.md), a tolerância diária em minutos, a consulta pessoal ao vivo e a decisão de energia continuam com seus contratos próprios.

## Regra e qualidade

Correção de dados de 11/12/2026, [coordenação #68](https://github.com/luisotvbim-sudo/CEP-ORQUESTRADOR/issues/68): o cálculo pertence ao domínio (`HoursPercentage`) e usa o histórico importado calculado pelo `TimeAnalysisEngine`. A base do índice contém dias úteis fechados com atividade informada e comparação válida. Sábados, domingos e hoje ficam excluídos. Placeholder VR `missing` não é observação; linha VR zero sem batidas não comprova atividade nem ausência. Batidas não vazias, intervalos, duração positiva e registros inválidos que exigem atenção são classificados separadamente. Nunca substituir fonte desconhecida por zero.

Nos dias restantes, a base é a soma das horas VR. **Percentual acumulado** = `100 × soma(Monday − VR) / soma(VR)`, com sinal. **Percentual de divergência** = `100 × soma(abs(Monday − VR)) / soma(VR)`. Para o acumulado, o limite usa a magnitude; para a divergência, o valor positivo. O critério é estritamente **maior que 7%**, antes de arredondar para apresentação. Exatamente +7% ou −7% não entra.

Exemplo: dois dias com VR de 8h e Monday de 9h/7h resultam em percentual acumulado 0% e percentual de divergência 12,5%. Os critérios não são intercambiáveis. Os identificadores técnicos permanecem `balance` e `divergence`; os textos ao usuário usam “percentual”.

Sem comparação ou com soma VR zero, os percentuais são nulos. Um dia fechado com Monday positivo e VR oficialmente zero, mas válido, integra o numerador do período quando a soma VR dos outros dias é positiva. Exemplo: 8h/8h e 2h/0h resultam em 25%; o segundo dia isolado fica sem percentual. Não descartar esse desvio confirmado.

Lacunas de outros dias não apagam o índice conhecido. `status` é `complete`, `partial`, `no_comparison` ou `zero_base`. `complete` descreve somente a disponibilidade da base útil fechada selecionada; não certifica jornada, ausência, completude individual da coleta ou atualidade ao vivo. `partial` acompanha índice conhecido quando existem exclusões/qualidade. Hoje tem `in_progress`; dias sem atividade informada têm `no_activity`; nenhuma observação utilizável, inclusive placeholder, tem `unobserved`. Dias fechados com atividade e comparação inválida contam em `incompleteDays` e trazem `monday_missing`, `vr_missing`, `odd_punches`, `running_timer` ou outros motivos originais. Perfil inativo conserva o histórico calculável e informa `inactive_profile`.

`HoursTotals.mondaySeconds/vrSeconds` preservam os totais conhecidos de cada fonte; `comparableMondaySeconds/comparableVrSeconds` usam exatamente os dias de `deltaSeconds` e `absoluteDivergenceSeconds`. A comparação principal deve usar esses campos pareados. O próprio `HoursPercentage` publica seus totais pareados, diferença e divergência: seu recorte adicional é útil/fechado e pode diferir de `HoursTotals`. `baseSeconds` é o VR dessa base. Valores indisponíveis continuam nulos; duração não é relógio e pode ultrapassar 24h.

`comparableDays` conta dias da base do índice, inclusive VR zero válido. `excludedDays` conta dias fora dessa base que não são lacunas fechadas com atividade; `incompleteDays` conta essas lacunas. Contadores adicionais discriminam `inProgressDays`, `noActivityDays`, `unobservedDays`, `zeroBaseDays` e `inactiveProfileDays` (qualidade pode sobrepor a base). `reasons` enumera os motivos; `aboveBalanceLimit` e `aboveDivergenceLimit` são decisões da API, antes de arredondar. `closedThrough` explicita o último dia fechado possível do recorte; hoje isolado retorna nulo.

Não se infere folga, feriado, qualidade de uma coleta sem cobertura registrada ou zero por ausência. O painel lê o banco; não reconsulta Monday/VR. Reprocessar as fontes é uma ação separada. Pessoas sem conta podem aparecer no painel, mas não recebem avisos.

## Contrato HTTP

Prefixo `/api/v1/organization/time-control/hours-panel`:

| Método/rota | Efeito |
|---|---|
| `GET ?from=AAAA-MM-DD&to=AAAA-MM-DD` | Pessoas, totais, percentuais, recortes diários e atalhos oficiais de período calculados no servidor |
| `POST /preview` | Destinatários ativos acima do limite e mensagem individual; nenhuma gravação/envio |
| `POST /send` | Revalidação, snapshot da análise, notificação individual, registro do envio e auditoria em uma transação |

POSTs recebem `{ requestId, from, to, criterion, day }`. `day` pode ser nulo para usar o período inteiro ou uma data interna para usar somente aquele dia. Intervalos são inclusivos, de até 90 dias, sem datas futuras. `requestId` não vazio é obrigatório para enviar. A validação no servidor não depende dos filtros do React.

Somente `OrganizationAdmin` e `SystemAdmin`. O primeiro permanece na sua organização; o segundo deve selecionar `organizationId` explicitamente. Leituras não têm cache e compartilham um snapshot PostgreSQL `RepeatableRead`. Destinatários exigem pessoa associada a uma conta ativa da mesma organização; a organização também deve estar ativa no envio. O envio vazio retorna 400, sem criar lote ou consumir cooldown.

Elegibilidade é separada do limite: `isNotificationEligible` e `notificationBlockReasons` vêm da API. Aviso diário exige dia útil fechado, comparação válida e base positiva, com conta e ambos os perfis ativos. Aviso do período pode usar índice parcial, mas lacunas fechadas com atividade (`incomplete_activity`) bloqueiam o envio. Hoje, dias sem atividade informada e sem observação não bloqueiam os dias válidos; a mensagem informa o corte fechado. Perfil/conta inativos bloqueiam avisos sem apagar o histórico. A prévia retorna `exclusions` com pessoa e motivos (`below_limit`, `no_comparison`, `zero_base`, `inactive_profile`, `inactive_account`, `incomplete_activity`); o Front não calcula destinatários.

O snapshot enviado contém exatamente os dias da base de `HoursPercentage`, incluindo dia VR zero válido, e os totais pareados correspondentes. Não selecionar anexos por `excludedDays == 0`: uma lacuna não excluída não pertence à comparação. Motor de análise ao vivo, batidas ímpares, energia, Windows e suas regras estritas permanecem inalterados. A projeção de resumo diário acrescenta motivos explicativos em `issues`, sem alterar o motor.

O envio usa lock organizacional compartilhado com o aviso manual existente e cooldown durável de um minuto. A mesma organização/autor/requestId e o mesmo conteúdo retornam o lote original, inclusive em concorrência; conteúdo diferente com a mesma chave retorna 409. Relatórios, notificações e auditoria são atômicos. Uma resposta de transporte perdida exige repetição deliberada com a mesma chave, sem retry automático.

O aviso é registrado na caixa CEP Horas. Registro, recebimento pelo aplicativo e leitura são estados diferentes; a resposta não afirma e-mail, toast ou leitura. O snapshot conserva `percentageAssessment` (critério, índice, limite, base VR e dias excluídos), independente da tolerância em minutos. Snapshots antigos continuam legíveis sem esse campo. As fontes não são apresentadas como uma nova coleta completa.

## Publicação e rollback

OpenAPI é gerado pela API executável e deve acompanhar os snapshots/tipos do Front. Implantar API antes do cliente web. O painel é web; não amplia allowlist do bridge nem altera o serviço/instalador Windows.

Não há mudança de schema: a verificação EF não identifica modelo pendente. Entretanto, relatórios de intervalos arbitrários passam a persistir o valor textual `Custom` em `AnalysisPeriod`. Consultas ao vivo e envio manual por período oficial rejeitam esse valor; a listagem de relatórios permite filtrá-lo.

**Uma imagem anterior ao suporte a `Custom` não é rollback válido após o primeiro envio do painel.** O commit de compatibilidade `76c8a3927645a5190089b1cc6fabcbe95191a8ca` aceita esse valor sem expor o painel e serve de base para construir uma imagem de rollback compatível. Construir e preservar essa imagem antes de habilitar o Front. Reverter primeiro o Front e, se necessário, a API para essa base ou uma correção posterior compatível. Não apagar relatórios para permitir uma imagem antiga. A imagem de compatibilidade não precisa de migration nem modifica os avisos existentes.

A atualização de pacotes de segurança .NET e ferramentas EF está separada no commit `bcd7eda`. Evidências de testes, imagens e eventual implantação ficam na Issue/PRs; presença deste documento não comprova deploy.

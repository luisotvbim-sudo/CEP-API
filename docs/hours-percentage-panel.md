# Painel de Horas: limite de 7%

Aditivo aprovado em 11/12/2026 na [Issue de coordenação #66](https://github.com/luisotvbim-sudo/CEP-ORQUESTRADOR/issues/66). Implementação aditiva sobre a main, sem importar a reestruturação completa da branch Claude. Este documento define o painel; o [resumo por organização/time/pessoa](hours-summary.md), a tolerância diária em minutos, a consulta pessoal ao vivo e a decisão de energia continuam com seus contratos próprios.

## Regra e qualidade

O cálculo pertence ao domínio (`HoursPercentage`) e usa o histórico importado calculado pelo `TimeAnalysisEngine`. A API exclui sábados, domingos e datas sem nenhum registro não removido em ambas as identidades da pessoa. Uma linha inválida ainda é registro: não se torna ausência nem zero.

Nos dias restantes, a base é a soma das horas VR. **Percentual acumulado** = `100 × soma(Monday − VR) / soma(VR)`, com sinal. **Percentual de divergência** = `100 × soma(abs(Monday − VR)) / soma(VR)`. Para o acumulado, o limite usa a magnitude; para a divergência, o valor positivo. O critério é estritamente **maior que 7%**, antes de arredondar para apresentação. Exatamente +7% ou −7% não entra.

Exemplo: dois dias com VR de 8h e Monday de 9h/7h resultam em percentual acumulado 0% e percentual de divergência 12,5%. Os critérios não são intercambiáveis. Os identificadores técnicos permanecem `balance` e `divergence`; os textos ao usuário usam “percentual”.

Sem dias considerados ou com base VR zero, os percentuais são nulos. Se qualquer dia considerado estiver parcial ou sem comparação calculável, o percentual do período fica nulo; não se usa uma base parcial como se fosse o período completo. O dia corrente importado mantém o tratamento parcial existente. Para uma análise fechada, selecionar uma data final anterior ao dia corrente. Contadores discriminam dias excluídos e incompletos. Horas conhecidas continuam visíveis, mesmo quando o percentual é indisponível.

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

O envio usa lock organizacional compartilhado com o aviso manual existente e cooldown durável de um minuto. A mesma organização/autor/requestId e o mesmo conteúdo retornam o lote original, inclusive em concorrência; conteúdo diferente com a mesma chave retorna 409. Relatórios, notificações e auditoria são atômicos. Uma resposta de transporte perdida exige repetição deliberada com a mesma chave, sem retry automático.

O aviso é registrado na caixa CEP Horas. Registro, recebimento pelo aplicativo e leitura são estados diferentes; a resposta não afirma e-mail, toast ou leitura. O snapshot conserva `percentageAssessment` (critério, índice, limite, base VR e dias excluídos), independente da tolerância em minutos. Snapshots antigos continuam legíveis sem esse campo. As fontes não são apresentadas como uma nova coleta completa.

## Publicação e rollback

OpenAPI é gerado pela API executável e deve acompanhar os snapshots/tipos do Front. Implantar API antes do cliente web. O painel é web; não amplia allowlist do bridge nem altera o serviço/instalador Windows.

Não há mudança de schema: a verificação EF não identifica modelo pendente. Entretanto, relatórios de intervalos arbitrários passam a persistir o valor textual `Custom` em `AnalysisPeriod`. Consultas ao vivo e envio manual por período oficial rejeitam esse valor; a listagem de relatórios permite filtrá-lo.

**Uma imagem anterior ao suporte a `Custom` não é rollback válido após o primeiro envio do painel.** O commit de compatibilidade `76c8a3927645a5190089b1cc6fabcbe95191a8ca` aceita esse valor sem expor o painel e serve de base para construir uma imagem de rollback compatível. Construir e preservar essa imagem antes de habilitar o Front. Reverter primeiro o Front e, se necessário, a API para essa base ou uma correção posterior compatível. Não apagar relatórios para permitir uma imagem antiga. A imagem de compatibilidade não precisa de migration nem modifica os avisos existentes.

A atualização de pacotes de segurança .NET e ferramentas EF está separada no commit `bcd7eda`. Evidências de testes, imagens e eventual implantação ficam na Issue/PRs; presença deste documento não comprova deploy.

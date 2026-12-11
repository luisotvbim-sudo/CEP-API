# Resumo diário do histórico

`GET /api/v1/organization/time-control/history` inclui `days: TimeAnalysisDay[]` em cada `WorkforcePersonHistoryResponse`, preservando `records` e parâmetros. A migration T3 adiciona o calendário de feriados global.

Os dias são todos os dias úteis do intervalo, em ordem crescente, exceto feriados que contam como tal para CLT. Sábado e domingo não aparecem nem em `days` nem em `records`. O filtro `source` limita os registros visíveis, mas os cálculos de cada dia usam as fontes necessárias à pessoa. A consulta mantém o isolamento por organização: ADM vê todas as pessoas da organização e Colaborador vê somente a própria associação, inclusive quando há filtro de pessoa.

`TimeAnalysisEngine.SummarizeImportedDays` prepara os registros de cada pessoa uma vez e calcula apenas as datas selecionadas. O histórico e o resumo de horas reutilizam o cálculo diário. A resposta traz durações em segundos, diferença Monday − VR, indicação de dia parcial e motivos de indisponibilidade com base nos registros importados.

- CLT sem nada nas duas fontes é `folga` somente em dia encerrado quando a cobertura individual VR inclui a data; sem cobertura é `incomplete`, com VR desconhecido. Hoje vazio é sempre `incomplete` com `partial: true`, `counted: false`, base e delta nulos, mesmo com linha VR de duração zero e batidas vazias. Com atividade VR sem Monday conta Monday zero. Com Monday sem batida VR coberta é `sem_ponto`, fora do índice.
- PJ sem Monday é `dia_morto` após encerrar o dia, contado como zero frente à meta de 8h. Hoje sem Monday permanece `incomplete` parcial, sem base ou delta.
- Duração nula/negativa e cronômetro aberto impedem total Monday; não se prolonga timer importado até o instante da consulta.
- VR sem batida coberta com Monday produz `sem_ponto`; sem cobertura produz `incomplete`. VR múltiplo ou inconsistente permanece desconhecido; batidas ímpares preservam o motivo do motor.
- Uma linha VR `missing` com duração nula e `timeCards: []` segue a mesma regra de ausência de batidas apenas se houver cobertura individual para o dia. Com Monday ausente em dia encerrado é `folga`; hoje vazio permanece `incomplete`. Com Monday positivo é `sem_ponto`, VR 0 conhecido e dia fora do índice. Sem cobertura ou com conteúdo inconsistente, permanece `incomplete`. Linha `reported` vazia de hoje também não gera comparação 0 = 0.
- No dia corrente, a jornada VR fica nula, sem estimar atividade após a importação. Datas futuras ficam parciais com totais nulos.
- Zero explicitamente válido permanece zero; diferença preserva segundos e sinal.
- Tolerância usa a configuração global atual. Não altera relatórios persistidos anteriormente.

Os totais representam dados importados e não comprovam cobertura completa, atualização ou saldo oficial. O consumidor deve informar essa limitação. Não use apenas um sucesso de sincronização da organização como prova de cobertura individual, pois a execução pode ter sido restrita ao escopo de outro usuário.

Ao modificar este contrato, verificar soma/deduplicação, sinais, ausência, nulos, timer aberto, dias parciais/futuros, filtro de fonte e acesso por organização/pessoa. Esta revisão documental não registra nova execução desses testes.

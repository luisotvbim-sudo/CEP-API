# Decisões e pendências — CEP-API

Verificação T31b (11/12/2026): a regra T31 de hoje vazio não altera dias fechados. CLT sem Monday e sem batidas VR em dia fechado continua `folga` quando há cobertura individual para a data; sem cobertura continua desconhecido. A ampliação D-1 do refresh não redefine hoje nem comprova cobertura fora do intervalo importado. As regressões usam cortes fixos e distinguem esses casos; o seed persistido em PostgreSQL mantém offset UTC. Nenhuma nova regra funcional foi introduzida.

Decisão T31 (11/12/2026): hoje vazio permanece `incomplete` parcial, fora da contagem e sem delta, mesmo com VR explicitamente zero ou cobertura completa. Para PJ, a ausência de Monday só vira `dia_morto` após encerrar o dia. Substitui a folga parcial vazia de T21/T21b. O refresh pessoal inclui obrigatoriamente o dia útil anterior, ignorando fins de semana e feriados contáveis na escolha do início; `PersonalRefreshIncludeYesterday` fica aceito por compatibilidade, sem efeito. O automático mantém a janela de 20 dias e reprocessa o dia útil anterior já às 7h. Pares VR válidos têm duração persistida mesmo sem total oficial; hoje sem total oficial usa estado de registro `partial`, e total oficial continua prioritário.

Decisão T23 (10/12/2026): reativação administrativa conserva a identidade da pessoa, conta e tipo; não recria sessão antiga. Identidade externa já ocupada exige resolução explícita antes da reativação. `faltou_lancar` no painel significa saldo negativo com pelo menos um dia fora da tolerância. O resumo pessoal informa `includesToday` conforme os dias efetivamente contados; ponto parcial de hoje vem das batidas VR presentes no snapshot, sem presumir cobertura ou fechamento. Datas de disparo do painel passam a ser persistidas mesmo quando a seleção resulta em zero destinatários. Em Hugo, os 17 min vieram de cortes diferentes: a web lia total do overview fresco e tarefas do banco importado. O simulador marca sua sessão corrente como `closed` e a corta no instante da requisição, portanto `running` só pode ser verdadeiro quando a fonte registra timer aberto ou fim futuro; não se deve inferir timer aberto a partir do crescimento do total. O overview diário agora inclui tarefas do seu próprio snapshot fresco. Publicação da migration e dos consumidores deve ser coordenada.

**T21b, 10/12/2026:** a linha VR `missing` produzida por relatório completo, com duração nula e `timeCards: []`, é ausência de batidas, desde que a cobertura individual VR inclua a data. Sem Monday, classifica `folga`; com Monday positivo, preserva `sem_ponto` e não conta o dia no índice. Sem cobertura, a linha segue desconhecida e o dia fica `incomplete`; dados `missing` inconsistentes não viram zero. Hoje coberto conserva a decisão T21 de `folga` parcial, mesmo antes do fim do dia. A homologação da completude e do prazo do relatório VR com a fonte real permanece em D-04.

**T21, 10/12/2026:** ausência de batidas VR vira zero conhecido somente quando `WorkforceSyncPersonCoverage` cobre a pessoa e a data; sem cobertura permanece desconhecida e o dia é `incomplete`. Isso restringe a classificação `folga` da T20. No painel, seleção individual respeita `criterion` quando informado (sem ele usa divergência), e devolve `dentro_do_indice` se há base e o índice não excede o limite, ou `sem_problema` sem base/problema confirmado. O critério passa a integrar a chave de conteúdo do `requestId`; isto substitui a regra T20 que o ignorava. A rota manual antiga com texto do ADM é comunicada a todas as contas ativas associadas no escopo mesmo sem problema, enquanto agendas automáticas e `panel-*` seguem a decisão 5-c; isto substitui a frase T17/T6 que sujeitava o texto manual à ocorrência. A migration `RecordPanelNoticeContext` guarda pessoa e critério para o histórico; exige backup validado e janela revisada. Front T22 deve regenerar o cliente e exibir nome, critério, período e exclusões, além de atualizar o texto da prévia manual. Homologação de fontes reais e desktop permanece pendente.

**T20, 10/12/2026:** a classificação `folga` só se aplica a CLT em dia útil já encerrado sem registros nas duas fontes; dia corrente vazio é parcial e desconhecido. Folga não entra na base, no índice ou nos avisos. A exclusão de envio é explicada por `convite_pendente` (convite não aceito), `removido` (pessoa desativada, somente seleção individual) e `sem_conta` (sem usuário ativo e sem convite pendente). O lote considera pessoas ativas acima do índice e informa separadamente destinatários elegíveis e excluídos. Com `personId`, o critério é ignorado. A migration `StorePanelNoticeExclusions` armazena o resultado excluído para replay idempotente; requer backup validado e janela revisada em produção. O setup descartável ativa todos os perfis fictícios por convite com a senha do ADM local, guardada fora do Git. O Front precisa atualizar tipos/cliente e exibir essas exclusões; publicação da API e Front deve ser coordenada.

**T17, 10/12/2026:** a regra "fins de semana e feriados não aparecem em nada" passa a valer no motor e nas leituras de histórico para CLT e PJ; 08/12/2026 é acrescentado ao calendário BH em migration própria, sem reescrever a migration antiga. A rota de feriados permite leitura autenticada por período e mantém escrita administrativa. O envio do painel conclui na transação e informa a contagem efetiva; a rota manual antiga continua assíncrona, com contagem zero enquanto pendente. O histórico mostra evidências por pessoa quando há aviso persistido. Front T8 deve usar `panel-*`, regenerar tipos/cliente/allowlist e publicar junto com o contrato; isto não comprova leitura pelo destinatário nem implantação.

**T6, 10/12/2026:** decisão 5-c do plano: nenhum aviso de horas corretas ou fonte indisponível; relatório interno pode existir sem notificação. Para o painel, `saldo` seleciona pelo módulo do percentual (inclui déficit), `divergencia` pelo percentual absoluto acumulado; índice sem base fica fora. Prévia lê histórico importado, e o envio refaz a leitura na transação PostgreSQL e retorna o total efetivo. Um `requestId` com zero destinatários também fica registrado para garantir idempotência. Texto livre do ADM é só complemento curto da frase gerada. Envios manuais ficam bloqueados em sábado, domingo e feriado que conta. T2 já fornece tipo PJ persistido e `IsActive`; o contrato ainda aguarda integração Front T8 e homologação com fontes reais.

**T15, 10/12/2026:** justificativa é uma batida CLT sem texto ou aprovação. Conta só nas 48h após criação; resolução usa batidas brutas do VR a até 30 minutos inclusive após sincronização completa do dia. Expiração sem cobertura deixa estado pendente, mas exclui a batida do cálculo. Horários ímpares/inválidos permanecem desconhecidos. Aviso `punch_justification` de não ajustada usa a caixa da T6, chave única por justificativa e publicação no próximo dia útil se a resolução ocorrer em fim de semana ou feriado que conta. Detalhes em [contrato T15](punch-justifications.md). A política geral antiga de casos textuais não se aplica a esta rota.

> **T3, 10/12/2026:** o plano de reestruturação prevalece sobre as regras antigas abaixo. Times, liderança, energia, PIN e telemetria estão descontinuados. Calendário, totais parciais e índice são descritos no [contexto atual](CONTEXTO-ATUAL.md). T2 foi integrada nesta branch para ativar PJ por pessoa.

Decisões de implementação T3: `acimaSaldo` compara o saldo percentual **assinado** com o limite; `acimaDivergencia` compara a divergência não negativa. Ambos usam `>` estrito. O critério `saldo` dos avisos T6 usa o valor absoluto do percentual, sem alterar o indicador assinado do painel. A semana PJ só recebe comparação de 40h ± 5h quando segunda a sexta inteiras estão no intervalo; os períodos livres continuam usando 8h por dia útil. Um dia PJ sem registro recebe status `dia_morto` e também a ocorrência de limite diário, pois a diferença é −8h. O seed considera todo `facultativo` como não feriado até edição do ADM.

Decisões T4: o painel expõe os dois indicadores e suas contagens separadas, para o Front escolher o destaque; a ordenação padrão é divergência percentual decrescente. Datas são inclusivas, limitadas a 366 dias e hoje fica parcial; a sexta-feira corrente parcial não fecha a semana PJ. `atualizadoEm` é a maior data de sincronização entre os registros lidos, ou nulo quando não há registros; não indica cobertura. Batidas VR ausentes ou inválidas ficam nulas no detalhe. O relatório Excel pertence ao Front; `hours-summary` foi substituído por painel e detalhe, com publicação coordenada necessária. O tipo via `EmploymentTypeResolver` e o estado ativo em `LimitsPanelService.ActivePeople` já estão integrados.

**T13, 10/12/2026 — massa local fictícia:** a geração Monday/VR Mais usa semente fixa, IDs externos estáveis e calendário BH; nomes e e-mails `@exemplo.test` não representam colaboradores reais. A associação automática CLT do setup é local e só ocorre após sincronizar e resolver ambos os IDs por e-mail. A associação PJ usa `employmentType: "pj"` e somente Monday. O índice de 7% medido na massa é indicador de validação da simulação, não substitui os testes de domínio.

Decisão do responsável em 05/10/2026: reduzir o mínimo de senha de 12 para 6 caracteres, conservando máximo de 200 e demais regras. Aplicável à ativação, recuperação e troca; requer alinhamento do Front e das mensagens de convite.

Revisão: 06/10/2026. As correções dos PRs #26 (leitura VR de hoje) e #27 (histórico pessoal e janela de 20 dias) foram integradas e publicadas na API sob `78a71e4c6d63e618a221dd9b14eb66328ec0efa2`; a [evidência](RELEASE-API-2026-10-06.md) não substitui homologação das fontes. Este registro distingue regras aprovadas, comportamento observado e lacunas. IDs D-01 a D-13 permanecem na [especificação](conciliacao-horas/especificacao-funcional.md).

## Regras consolidadas

- Dia de negócio São Paulo, semana segunda e sprint dias 1/15; corte único para duas fontes; sem jornada após meia-noite no contrato aprovado.
- Tolerância global inicial de 30 minutos simétricos, comparação em segundos, limite exato permitido. Configurações/agendas globais, dados/destinatários organizacionais.
- API calcula e autoriza. Monday/VR somente no servidor; front apresenta resultados e nulos. Associação por IDs externos, atribuição Monday ao profissional e herança do pai quando cabível.
- Avisos iniciais 10h/11h50/17h em dias úteis; 10h somente ontem civil. Relatório diário não é popup. Recuperação integral dos avisos já gerados quando o cliente volta, sem descartá-los pela idade.
- Web cookie protegido de mesma origem; desktop sessão no host; ativação de convite sem sessão. Grants plugin até 72h são contrato diferente.
- Energia avaliada ao vivo para o solicitante; WPF revalida, Windows executa. PIN dedicado abre cinco minutos individuais; erro HTTP não é offline.

Fontes: [contrato aprovado](conciliacao-horas/contrato-analises-notificacoes.md), [implementação](time-notifications.md), [sessão web](browser-sessions.md), [importação](workforce-admin-integration.md), [energia](power-action-check.md) e [PIN](power-admin-unlock.md).

## Comportamentos que limitam o produto atual

| Tema | Código observado | Consequência |
|---|---|---|
| Transferência de time | `TimeControlAccessService` usa vínculo vigente hoje | Líder atual vê registros anteriores; não há atribuição histórica por time |
| Sobreposição Monday | `TimeAnalysisEngine` deduplica mesma chave e soma sessões distintas | Não prometer duração única de intervalos simultâneos ou ocorrência própria de sobreposição |
| Agregados (histórico) | T3 soma apenas dias contados e informa contagens | Lacunas não anulam saldo e divergência; percentuais só existem com base positiva |
| Histórico | `SummarizeImportedDay` não estende sessões e VR atual fica nulo | Snapshot importado não é decisão atual nem prova de cobertura |
| VR no dia corrente | `reports/work_days` omitiu 06/10/2026 em leitura autorizada, enquanto `reports/time_cards` trouxe registros para a mesma identidade e data; o adaptador consulta este último quando falta a linha de hoje | Consulta vazia mantém nulo; não comprova ausência de batidas nem prazo de atualização do relatório de jornada |
| Relatórios | GET analyses lista banco | Consultar não reavalia fontes nem resolve ocorrências |
| Agendador | Recupera slots do mesmo dia, não dias anteriores nunca enfileirados | Interrupção do servidor pode deixar lacunas de execução; pendentes já geradas continuam recuperáveis |
| Plugin grant | `installationId`/versão são validados/auditados; grant não inclui vínculo criptográfico ao dispositivo | Não prometer proteção por hardware ou revogação offline imediata |

## Pendências preservadas

| ID | Próxima definição ou validação |
|---|---|
| D-01 | Retroatividade/reprocessamento, vigência e classificações adicionais; snapshots não devem mudar silenciosamente |
| D-02 | Homologar travessia de dia e casos reais; não criar jornada noturna por inferência |
| D-03 | Política de sessões simultâneas, atividades compartilhadas e novas categorias/boards |
| D-04 | Cobertura/campos/semântica das fontes reais; confirmar com a VR o prazo e a completude dos relatórios de jornada e de registros no dia corrente. Total oficial VR e atribuição Monday ainda precisam de validação ampla com dados autorizados |
| D-05 | Acesso após transferência, atribuição histórica por time e futura decisão/exportação de períodos anteriores |
| D-06 | Prazo de lançamento, limite de atualidade e recuperação de execução perdida em outro dia |
| D-07 | Casos/justificativas, mudança após fechamento, reabertura e competência mensal |
| D-08 | Feriados/férias/afastamentos/escalas e política de reuniões/treinamentos/dias dispensados |
| D-09 | Prazos/escalonamento/delegação e eventual política de mensagens administrativas fora da análise; envios de horas em fins de semana e feriados que contam já estão bloqueados na T6 |
| D-10 | Planilha/PDF, impressão, colunas e comentários exportados |
| D-11 | Retenção/remoção de relatórios/notificações/auditoria/casos/anexos e prova de backup/restore externo |
| D-12 | Download/impressão no WebView e homologação Windows do instalador/atualizador na versão responsável |
| D-13 | Metas mensuradas de desempenho, carga e disponibilidade |

Versão efetivamente implantada, jobs/timers ativos, SMTP real, cobertura Monday/VR, restauração externa e homologação Windows exigem evidências operacionais. Health público não responde essas perguntas. Indisponibilidade dos chats antigos não impede análise do código; justificativa não documentada permanece lacuna, sem aprovação inventada.

A [fila transversal](https://github.com/luisotvbim-sudo/CEP-ORQUESTRADOR/issues) registra prioridade, dono, dependências e aceite. Pendência não é autorização automática para mudança funcional. Novas decisões devem ficar versionadas junto à entrega.

Decisões locais T5 (10/12/2026): o slot das 20h está incluído; cada slot é tentado apenas durante seu primeiro minuto, e uma tentativa já registrada não é repetida no mesmo slot. A atualização pessoal usa hoje por padrão, com ontem configurável; o limite é contado desde o início da última tentativa pessoal. `atualizadoEm` exige cobertura completa de todas as fontes associadas à pessoa para o período consultado. Códigos GraphQL do Monday são persistidos somente após allowlist; a mensagem exibida é fixa por categoria para não expor conteúdo da fonte. A representação definitiva de PJ/removido depende da junção T2.

Decisão histórica do responsável em 05/10/2026: sincronização normal passou a 17 dias inclusivos (hoje e 16 anteriores), apresentada no Front como Atualizar sprint. O esclarecimento de 06/10/2026 abaixo substitui esse limite. Full/bootstrap continua em 90 dias; autorização e períodos oficiais Sprint (1–14 e 15–fim) permanecem iguais. Janela móvel de atualização não redefine o período de análise.

Esclarecimento do responsável em 06/10/2026 (Issue CEP-ORQUESTRADOR #30) substitui apenas a janela normal acima: até 20 dias inclusivos (hoje e 19 anteriores) nas duas fontes. A própria associação e o próprio histórico ficam acessíveis sem vínculo vigente com time; o acesso a colegas ainda depende do vínculo de liderança vigente. Full/bootstrap de 90 dias e períodos oficiais de análise permanecem iguais.

Refatoração de 06/10/2026 mantém as decisões vigentes e não amplia produto. Nenhuma rota sem consumidor local foi retirada. A separação do scheduler exige conservar sua execução sob o lock do processador; ver [registro e validação](REFATORACAO-INTERNA-2026-10-06.md).

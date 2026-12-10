# Resumo de horas

`GET /api/v1/organization/time-control/hours-summary?from=AAAA-MM-DD&to=AAAA-MM-DD` exige `OrganizationAdmin` ou `SystemAdmin` com organização selecionada. O período é inclusivo, sem datas futuras e limitado a 90 dias. A resposta contém totais da organização e uma linha por pessoa associada, sem agrupamento por time.

A leitura usa registros importados, feriados e limites globais no mesmo snapshot PostgreSQL. Não consulta fontes, dispara jobs nem prolonga timers. Sábado e domingo não entram; CLT sem registros nas duas fontes é folga, e Monday sem VR é `sem_ponto` fora dos totais. PJ sem Monday é dia morto contado como zero frente à meta diária. Totais e índices somam só dias contados; sem base positiva, percentuais são nulos. Os DTOs incluem base, saldo %, divergência %, flags de limite e contagens. O contrato efetivo está em [OpenAPI](openapi-current.json). A seleção CLT/PJ real depende da junção T2.

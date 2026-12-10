# Resumo de horas

`GET /api/v1/organization/time-control/hours-summary?from=AAAA-MM-DD&to=AAAA-MM-DD` exige `OrganizationAdmin` ou `SystemAdmin` com organização selecionada. O período é inclusivo, sem datas futuras e limitado a 90 dias. A resposta contém totais da organização e uma linha por pessoa associada, sem agrupamento por time.

A leitura usa registros importados e a tolerância no mesmo snapshot PostgreSQL. Não consulta fontes, dispara jobs nem prolonga timers. Dias sem dados mantêm valores desconhecidos nulos. O contrato efetivo está em [OpenAPI](openapi-current.json).

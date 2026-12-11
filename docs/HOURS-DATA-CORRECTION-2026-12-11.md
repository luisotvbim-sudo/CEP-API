# Evidência local da correção dos dados de Horas

Coordenação: [Issue #68](https://github.com/luisotvbim-sudo/CEP-ORQUESTRADOR/issues/68), demanda pai #67. Base `672721904c10325ef1434c2ebdf4df3f9a6d7429`; primeiro commit executável `109057ce2bf6fb9dfb8e3e8425f1ca59cf28fb10`. Contratos: [painel](hours-percentage-panel.md) e [resumo](hours-summary.md).

A correção explicita bases pareadas, mantém índice parcial conhecido e separa limite de elegibilidade para avisos. O anexo usa os mesmos dias do índice. Não houve mudança de entidades, migrations, regras estritas de cálculo, batidas ímpares, energia ou Windows.

QA independente identificou posteriormente JSON legado válido com raiz fora de objeto (`[]`, `null`, número ou string). O classificador trata esses dados como atividade desconhecida; o leitor estrito VR retorna nulo em vez de lançar exceção. Esse endurecimento contra nulos mantém a decisão de energia inconclusiva e não libera ações. As formas válidas e as regras de batidas não mudam. A prévia só usa `below_limit` quando o percentual é conhecido; base zero e ausência de comparação conservam seus motivos precisos.

## Validação executada

- `dotnet build CEP-API.sln -m:1`: passou, zero avisos/erros.
- `dotnet test tests/CepApi.UnitTests -m:1`: 192 testes aprovados após incorporar a QA independente (162 na primeira entrega; 170 após o endurecimento JSON).
- `dotnet test tests/CepApi.IntegrationTests --filter 'FullyQualifiedName~Hours' -m:1`: 3 testes aprovados, PostgreSQL 17 via Testcontainers descartáveis.
- `dotnet test tests/CepApi.IntegrationTests -m:1`: 100 testes aprovados após incorporar a QA independente (99 na primeira entrega), incluindo isolamento, sessões, energia, notificações e projeções.
- `dotnet ef migrations has-pending-model-changes --no-build --project src/CepApi.Infrastructure --startup-project src/CepApi.Api`: nenhuma mudança pendente.
- `docs/openapi-current.json` regenerado por HTTP da API compilada isolada em localhost, trabalhadores de avisos/e-mail desabilitados; nenhuma dependência de dados produtivos para a geração. O serviço local foi encerrado após a captura.
- `git diff --check`: passou.

Regressões sintéticas cobrem limite exato de 7% sem arredondamento, compensação, base zero, VR oficial zero contribuindo à base agregada, lacuna com atividade, hoje, placeholder/zero vazio, perfil e conta inativos, batidas ímpares, bases distintas, escopo de time/organização, prévia/envio e anexo persistido.

QA independente, em checkout próprio, validou 22 casos unitários e uma integração PostgreSQL sobre o produto `e5026f8aedf13c3e6bfaa0252179367f09e8aaa1`. Os testes foram incorporados no commit `fdeb20dea803dc4e9f2c9a7e31904bc3cc38609d` e as suites completas 192/100 foram repetidas com sucesso. Imagem local do produto: `cep-api:hours-data-correction-e5026f8`; commits posteriores de testes/documentação não alteram seu binário.

## Reprodução anonimizada

O extrato privado somente de leitura, sem nomes, e-mails ou identidades externas, foi reproduzido localmente com o domínio desta branch. Dados e programas permanecem em `.local`, ignorados pelo Git; nenhum extrato é versionado. O replay é evidência do cálculo sobre o snapshot, não nova coleta ou homologação das fontes.

| Recorte | Pessoas | Índices antes | Índices corrigidos |
|---|---:|---:|---:|
| 05–11/12 | 24 | 0 | 21 |
| 05–10/12 | 24 | 0 | 21 |
| 10/12 | 24 | 15 | 15 |
| 01–11/12 | 24 | 0 | 22 |
| 30/11–04/12 | 24 | 18 | 22 |

No caso sintético equivalente ao problema relatado, Monday conhecido 02:50 e VR conhecido 28:15 têm base comum 02:50/09:02, diferença −06:12 e índice −68,634686…%. Duas lacunas fechadas com atividade mantêm o índice parcial e bloqueiam o aviso de período. Não subtrair os totais conhecidos de datas diferentes.

## Limites e integração

Publicar API antes do Front que consome os novos campos; o Front recebeu o snapshot real e deve atualizar tipos, apresentação, prévia e exportação. Campos antigos são preservados, mas a semântica do índice passa a parcial explícita. Rollback continua exigindo suporte ao valor persistido `Custom`, conforme o contrato do painel. Não houve merge, deploy, SSH, envio de avisos reais ou alteração do mock principal do usuário. CI, revisão independente e homologação do fluxo autenticado permanecem evidências separadas.

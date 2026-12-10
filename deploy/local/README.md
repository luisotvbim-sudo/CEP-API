# CEP Local

O setup T17 usa UTF-8 com BOM para execução em Windows PowerShell 5.1, lê o cenário com `-Encoding UTF8` e envia corpos JSON em bytes UTF-8 com `charset=utf-8`. O simulador responde JSON UTF-8. O convite local usa `https://localhost:${CEP_HTTPS_PORT:-18080}` para ativação, download e portal; a página `/download` precisa existir no Front usado pelo ambiente.

Requer Docker Desktop com Linux containers, OpenSSL, curl.exe e PowerShell 5.1 ou 7. Defina `FRONT_DIR` para a pasta do checkout CEP-FRONT. O build usa o Dockerfile existente do Front. Se o checkout estiver em conflito, o setup exporta seu HEAD versionado para um contexto temporário dentro de `.secrets/`; alterações locais não resolvidas não entram na imagem.

```powershell
$env:FRONT_DIR = 'C:\Users\LuizOtavio\source\repos\claude-cep\CEP-FRONT'
pwsh deploy/local/setup.ps1
# ou: powershell -File deploy/local/setup.ps1
```

Site e API: `https://localhost:18080` (somente loopback). Mailpit: `http://localhost:18025`. O setup cria um certificado temporário autoassinado em `deploy/local/.secrets/`; aceite a exceção do navegador para localhost. O login web usa cookie `__Host-cep-session` seguro. E-mail e senha do SystemAdmin ficam em `.secrets/admin_email` e `.secrets/admin_password`; os do ADM da organização ficam em `.secrets/org_admin_email` e `.secrets/org_admin_password`. Nenhum segredo é versionado. A organização **Conceito Engenharia** tem slug `cep-local`. O setup é repetível, executa uma sincronização completa, ativa o ADM pelo convite capturado no Mailpit, associa as 38 pessoas CLT e 7 PJ por IDs externos encontrados pelo e-mail e ativa as 45 contas fictícias pelos códigos de convite do Mailpit. Todas usam a senha guardada em `.secrets/org_admin_password`; e-mails individuais estão em `tools/fake-sources/scenarios.json`. O Compose local permite 100 chamadas por minuto às rotas de autenticação para essa carga fictícia; isso não altera o limite dos demais ambientes. Em execuções posteriores, contas já ativas são preservadas e convites pendentes antigos são reenviados antes da ativação. Também liga o envio automático de avisos neste ambiente local; o padrão de produção continua desligado. Os avisos aparecem na caixa do app, enquanto o Mailpit mostra os e-mails do ambiente.

Edite `tools/fake-sources/scenarios.json` para mudar nomes, e-mails, perfis ou a semente. Cada requisição relê o arquivo; o cache de itens Monday é invalidado pelo horário de modificação. Os 90 dias úteis anteriores e hoje (se útil) são gerados por `seed + id + data`, sem overrides manuais. A lista versionada `tools/fake-sources/holidays-bh.json` inclui os feriados de BH do orquestrador para 2027–2029 e as datas de 2026; fins de semana e feriados não produzem registros. Cada dia Monday tem 2–6 tarefas; o VR tem quatro batidas cujo total corresponde ao perfil. Ausência de fonte permanece ausência.

Os 45 nomes e e-mails são fictícios (`@exemplo.test`): 38 CLT e 7 PJ. Perfis: pontual, esquecimento no Monday, excesso no Monday, hora extra, férias, falta pontual no VR, PJ regular, PJ irregular e PJ com dias mortos. Os IDs Monday 1001–1009 preservam Alice–Iris. A associação PJ usa `employmentType: "pj"` e somente `mondayIdentityId`; qualquer erro HTTP interrompe o setup, inclusive falha na ativação de uma conta.

```powershell
pwsh deploy/local/reset.ps1   # remove volumes e recria o ambiente
docker compose -p cep-local down  # para; mantém volumes
```

Para validar ao lado de `cep-local`, escolha projeto, portas e sub-rede exclusivos; `reset.ps1` passa os mesmos parâmetros ao setup e remove **somente** os volumes do projeto selecionado:

```powershell
$env:FRONT_DIR = 'C:\Users\LuizOtavio\source\repos\claude-cep\CEP-FRONT'
powershell -File deploy/local/reset.ps1 -Project cep-t13 -HttpsPort 18081 -MailpitPort 18026 -Subnet 172.29.45.0/24 -IpRange 172.29.45.128/25 -ProxyIp 172.29.45.2
```

Os segredos desse projeto ficam em `.secrets/cep-t13/`. Para parar: `docker compose -p cep-t13 -f deploy/local/compose.yaml down --volumes`, com as variáveis `FRONT_DIR`, `POSTGRES_PASSWORD` e `HMAC_KEY` definidas para interpolação. O verificador da massa é `docker compose ... run --rm --entrypoint python fake-sources /app/check.py`.

`setup.ps1 -ReuseImages` (ou `reset.ps1 -ReuseImages`) reutiliza imagens já construídas para repetir a validação quando o checkout do Front está em edição. A primeira execução ainda requer imagens existentes ou um build bem-sucedido.

Após executar `setup.ps1`, o `docker compose down` também requer `FRONT_DIR`, `POSTGRES_PASSWORD` e `HMAC_KEY` no ambiente para interpolar o Compose; o script `reset.ps1` lê os valores em `.secrets/`. Para parar de forma simples: `docker compose -p cep-local down`.

A rede da API, do banco, da web e do simulador é `internal: true`, sem rota Docker de saída. Apenas proxy e Mailpit também entram na rede de borda e publicam portas no loopback do host. O certificado HTTPS do simulador é confiado pela API somente via `SSL_CERT_FILE`. O simulador espelha os campos e a paginação consumidos pela versão atual da API; não é um clone geral das APIs externas.

O Dockerfile local faz restore com auditoria NuGet habilitada, usando os pacotes atualizados na T12.

## Justificativa de ponto no simulador

Fabio (`vr_id: 2006`) e Natália (`vr_id: 2032`) têm uma batida ausente no último dia útil anterior a hoje. Após lançar a justificativa no CEP, edite `tools/fake-sources/scenarios.json` e inclua `"2006"` ou `"2032"` em `adjusted_recent_punches` para simular o ajuste posterior no VR. O simulador relê o arquivo a cada requisição; execute uma sincronização da API para importar o ajuste. Remova o ID da lista para voltar ao cenário de batida faltante.

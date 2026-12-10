# CEP Local (T11)

Requer Docker Desktop com Linux containers, OpenSSL, curl.exe e PowerShell 5.1 ou 7. Defina `FRONT_DIR` para a pasta do checkout CEP-FRONT. O build usa o Dockerfile existente do Front; a branch atual desse checkout determina a interface exibida.

```powershell
$env:FRONT_DIR = 'C:\Users\LuizOtavio\source\repos\claude-cep\CEP-FRONT'
pwsh deploy/local/setup.ps1
# ou: powershell -File deploy/local/setup.ps1
```

Site e API: `https://localhost:18080` (somente loopback). Mailpit: `http://localhost:18025`. O setup cria um certificado temporário autoassinado em `deploy/local/.secrets/`; aceite a exceção do navegador para localhost. O login web usa cookie `__Host-cep-session` seguro. E-mail e senha do SystemAdmin ficam em `.secrets/admin_email` e `.secrets/admin_password`; nenhum segredo é versionado. A organização local tem slug `cep-local`. O setup é repetível e executa uma sincronização completa.

Edite `tools/fake-sources/scenarios.json` para mudar os dados sem reiniciar o simulador. Cada requisição relê o arquivo. As chaves `-1` e `-2` em `overrides` referem-se, respectivamente, ao último e ao penúltimo dia útil anterior; `0` é hoje, caso seja dia útil. Sábados e domingos não produzem dados. Os campos `monday_minutes` e `vr_minutes` são durações em minutos; `null` representa ausência. `timer_running` deixa a sessão Monday de hoje aberta.

```powershell
pwsh deploy/local/reset.ps1   # remove volumes e recria o ambiente
docker compose -p cep-local down  # para; mantém volumes
```

Após executar `setup.ps1`, o `docker compose down` também requer `FRONT_DIR`, `POSTGRES_PASSWORD` e `HMAC_KEY` no ambiente para interpolar o Compose; o script `reset.ps1` lê os valores em `.secrets/`. Para parar de forma simples: `docker compose -p cep-local down`.

A rede da API, do banco, da web e do simulador é `internal: true`, sem rota Docker de saída. Apenas proxy e Mailpit também entram na rede de borda e publicam portas no loopback do host. O certificado HTTPS do simulador é confiado pela API somente via `SSL_CERT_FILE`. O simulador espelha os campos e a paginação consumidos pela versão atual da API; não é um clone geral das APIs externas. PJ só poderá ser associado quando o contrato de cadastro de PJ da tarefa T2 estiver integrado.

O Dockerfile local desativa `NuGetAudit` apenas durante o restore da imagem: as versões atualmente travadas no repositório falham o build com novos avisos de vulnerabilidade tratados como erro. Isso não altera dependências nem a política do build principal/CI.

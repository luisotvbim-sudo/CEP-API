# Controle de energia — descontinuado

A decisão de energia foi retirada em T1. Apenas as rotas autenticadas de transição `power-action-check` e `power-action-status` retornam `decision: "allowed"`, `code: "administrative_override"`, `message: "Controle de energia desativado."`, `analysis: null`, `override: true` e `unlockedUntil` cinco minutos após o relógio do servidor para ações válidas. Esse formato é exigido pelo MSI antigo e não representa uma liberação persistida. Ação inválida continua HTTP 400. Consulte [contexto atual](CONTEXTO-ATUAL.md).

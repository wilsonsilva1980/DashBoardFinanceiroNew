# Proposal

## Why

Hoje os logs técnicos da API existem só no console: não há destino durável nem consultável, o escopo de log não traz tenant/espaço/usuário, o `X-Correlation-Id` recebido é aceito sem validação e a linha de requisição não registra duração nem é emitida quando a requisição falha. Gravar esses logs no MongoDB, de forma opcional e sem afetar as operações financeiras, dá rastreabilidade operacional ligada à auditoria de negócio pelo identificador de correlação.

## What Changes

- Adicionar um destino de logs no MongoDB, opcional e desligado por padrão, que grava os eventos do `ILogger` de forma assíncrona e em lote, como destino secundário e *best-effort*; o console continua sendo o destino principal.
- Sanitizar todo evento antes do envio: redação de chaves sensíveis compartilhada com a auditoria, truncamento de mensagens e propriedades, nunca gravar payloads, cookies, cabeçalhos de autenticação/CSRF, parâmetros SQL ou mensagens de exceção; registrar o tipo da exceção sempre e o *stack trace* apenas em Development/Staging ou quando habilitado explicitamente.
- Garantir que indisponibilidade ou lentidão do MongoDB nunca bloqueie nem altere requisições: fila limitada com descarte contabilizado, timeouts curtos, retry limitado e pausa após falhas repetidas.
- Criar no MongoDB, de forma idempotente, a coleção `application_logs` com índices de consulta e expiração automática (TTL) configurável.
- **BREAKING (comportamento observável)**: o valor de `X-Correlation-Id` recebido passa a ser validado (tamanho e caracteres); valores inválidos são substituídos por um identificador gerado pelo servidor, que é o devolvido no cabeçalho de resposta, em `ProblemDetails` e gravado na auditoria.
- Registrar a linha de conclusão de toda requisição — inclusive com falha — com método, caminho sem query string, status e duração, e enriquecer o escopo de log com tenant, espaço e usuário quando o contexto autenticado estiver resolvido.
- Disponibilizar o MongoDB local via Docker Compose (perfil `mongo`), com imagem fixada por digest, porta apenas em `127.0.0.1`, autenticação ligada, usuários de escrita e de leitura com privilégio mínimo e senhas fora do git.

## Capabilities

### New Capabilities

- `application-logging`: registro técnico e operacional da aplicação — correlação de requisições, conteúdo seguro dos eventos, envio opcional e resiliente para o MongoDB e sua retenção.

### Modified Capabilities

- Nenhuma. A capacidade `audit-trail` continua exigindo um identificador de correlação; a validação do cabeçalho muda apenas qual valor é usado quando o recebido é inválido, sem alterar requisitos de auditoria.

## Impact

- Backend: `Financeiro.Infrastructure` (novo provider de log, opções, sanitização compartilhada extraída do `AuditWriter`, criação de índices), `Financeiro.Api` (`Program.cs`, `CorrelationMiddleware`, `ApiExceptionHandler`, enriquecimento após `FinancialContextMiddleware`). `Domain` e `Application` não recebem pacotes, preservando `DependencyTests`.
- Dependências: novo pacote `MongoDB.Driver` em `Directory.Packages.props`, apenas em Infrastructure, com `packages.lock.json` regenerados.
- Configuração: seção `MongoLogging` em `appsettings.json` (desligada) e `ConnectionStrings:MongoLogging` somente via User Secrets ou variável de ambiente.
- Infra local: `Projetos/infra/compose.yaml`, `images.env`, `.env.example`, script `infra/mongo/init/01-logging.js` e `scripts/dev/database.sh` (novo valor `mongo`). Postgres e SQL Server continuam funcionando com ou sem o Mongo ativo.
- Testes: unitários do provider/sanitização, integração da API para correlação/duração/escopo, e testes com MongoDB real em categoria própria, com falha explícita quando a configuração faltar.
- Fora de escopo: logs de eventos de negócio nos serviços (importação, pagamentos), tela/API de consulta de logs, logs do `Financeiro.Migrator` e do frontend, adoção de Serilog, *replica set*/produção do MongoDB, pipeline de CI e a remoção de credenciais do `appsettings.Development.json`.
- Referência: `docs/anchors/mongodb-application-logging-anchor.md`.

# Design

## Context

Motivação em [proposal.md](./proposal.md); comportamentos em [spec.md](./specs/application-logging/spec.md); levantamento completo em `docs/anchors/mongodb-application-logging-anchor.md`.

Estado atual relevante:

- O logging usa só o `ILogger` padrão (console). Há dois pontos de log na API: `CorrelationMiddleware` (conclusão da requisição, dentro de um `BeginScope` com `CorrelationId`, `TraceId`, `RequestPath`) e `ApiExceptionHandler` (tipo da exceção, status, correlação, caminho; um comentário proíbe logar mensagens de exceção).
- `CorrelationMiddleware` é o primeiro middleware, roda antes de `UseExceptionHandler`, aceita o cabeçalho sem validação e sobrescreve `HttpContext.TraceIdentifier`. `HttpRequestActor.CorrelationId` lê `TraceIdentifier`, que vai para `AuditRecord.CorrelationId`. O log de conclusão fica depois de `await next`, fora de `finally`, e não mede duração.
- Tenant, espaço e usuário só ficam conhecidos depois de `UseAuthentication` + `FinancialContextMiddleware` (`ScopeResolver.ResolveAsync`), ou seja, dentro do pipeline aberto por `CorrelationMiddleware`.
- `DependencyTests` proíbe qualquer `PackageReference` em `Domain` e `Application`. Pacotes ficam em `Directory.Packages.props`, com `packages.lock.json` e restore em `--locked-mode`; warnings são erros.
- A redação de dados sensíveis existe só em `AuditWriter` (lista `SensitiveNames` + `Redact` recursivo em `JsonNode`).
- `scripts/test/provider.sh` executa `Financeiro.Infrastructure.IntegrationTests`, `Api.IntegrationTests` e `Migrations.Tests` **inteiros**, sem filtro; o comando padrão sem banco usa `--filter 'Category!=Database'`.
- `Financeiro.Api.csproj` já tem `UserSecretsId`. Docker Compose 5.7.1; porta `57017` livre.

## Goals / Non-Goals

**Goals:**

- Destino MongoDB plugável no `ILogger` existente, sem reescrever os pontos de log atuais e sem tocar em `Domain`/`Application`.
- Isolamento total entre o destino de logs e o caminho das requisições.
- Infra local reproduzível e com privilégio mínimo, sem alterar o fluxo atual de Postgres/SQL Server.

**Non-Goals:**

- Verificação de saúde do destino de logs em `/health` (o `/health` atual não muda).
- Buffer em arquivo local durante indisponibilidade prolongada do MongoDB.
- Amostragem de logs por ambiente; níveis seguem `Logging:LogLevel` e `MongoLogging:MinimumLevel`.
- Mudanças em `HttpRequestActor` ou no modelo de auditoria.

## Decisions

### 1. `ILoggerProvider` próprio com fila limitada e gravação em lote

Em `Financeiro.Infrastructure/Logging/`: `MongoLoggerProvider` (`ILoggerProvider` + `ISupportExternalScope`) cria loggers que, em `Log`, montam um `LogEntry` já sanitizado e chamam `TryWrite` num `Channel<LogEntry>` limitado (`BoundedChannelFullMode.Wait` + `TryWrite`, que devolve `false` quando cheio e permite contar descartes; `DropWrite` descartaria sem sinalizar). Um `BackgroundService` (`MongoLogWriter`) drena a fila e grava com `InsertManyAsync(IsOrdered = false)` quando atinge `BatchSize` ou a cada `FlushIntervalSeconds`. Em `StopAsync`, faz uma última drenagem limitada por um timeout curto.

A gravação fica atrás de uma interface interna (`ILogDocumentSink`) para que os testes unitários usem um sink falso sem MongoDB.

Alternativa descartada: Serilog + sink MongoDB (decisão do usuário). Introduziria uma segunda abstração de logging e mais dependências sob `--locked-mode`.

Para evitar recursão, o provider ignora as categorias do próprio namespace de logging e as do driver (`MongoDB.*`). Erros internos vão para `Console.Error`, com limite de frequência.

### 2. Resiliência: timeouts curtos, retry limitado e pausa

`MongoClientSettings` com `ServerSelectionTimeout`, `ConnectTimeout`, `SocketTimeout` e `WaitQueueTimeout` vindos de `MongoLoggingOptions` (padrão 2–3 s) e `MaxConnectionPoolSize` pequeno (5). Um lote que falha é tentado de novo até 3 vezes, com backoff exponencial curto. Depois disso, o lote é descartado e somado a `droppedCount`, e o writer entra em pausa (circuit breaker simples) por um intervalo crescente até um teto, para então tentar de novo. Durante a pausa a fila continua limitada, então o excesso é descartado em `TryWrite`. O total de descartes é escrito no console no máximo uma vez por minuto quando houver descarte novo.

### 3. Correlação validada no `CorrelationMiddleware`

Regex/loop fixo: 1–128 caracteres em `[A-Za-z0-9._:-]`. Os dois-pontos entram porque o `TraceIdentifier` padrão do Kestrel os contém. O valor inválido é descartado sem ser logado, e o servidor usa `context.TraceIdentifier` (valor original do Kestrel). Como o valor efetivo continua indo para `TraceIdentifier`, `ProblemDetails`, `HttpRequestActor` e auditoria passam a receber o valor validado sem nenhuma outra alteração.

A medição usa `Stopwatch.GetTimestamp`/`GetElapsedTime`. O log de conclusão vai para um `finally`. Exceções não tratadas são convertidas por `UseExceptionHandler`, que fica *depois* desse middleware, então o status lido no `finally` já é o final. Se uma exceção ainda escapar, o evento registra 500, que é o status que o servidor devolve.

### 4. Enriquecimento com tenant/espaço/usuário por contexto mutável da requisição

`BeginScope` aberto depois da autenticação não alcançaria o log de conclusão, emitido por `CorrelationMiddleware` fora desse escopo. Por isso, `CorrelationMiddleware` cria um `RequestLogContext` (classe mutável, guardada em `HttpContext.Features`) e o inclui no seu `BeginScope` como estado. `FinancialContextMiddleware`, após `ResolveAsync`, preenche `UserId`, `TenantId` e `SpaceId` a partir do `FinancialScope`. Requisições autenticadas sem espaço selecionado recebem só `UserId`. O provider lê esse objeto ao percorrer os escopos (`IExternalScopeProvider.ForEachScope`) e o serializa em `scope`. Assim todos os logs emitidos dentro da requisição, inclusive o de conclusão, recebem os IDs conhecidos até o momento da emissão.

Alternativa descartada: segundo `BeginScope` em `FinancialContextMiddleware`. Não cobriria o evento de conclusão nem o `ApiExceptionHandler`.

### 5. Sanitização compartilhada com a auditoria

Extrair de `AuditWriter` um `SensitiveDataRedactor` em `Financeiro.Infrastructure` com a lista-base (`password`, `passwd`, `token`, `cookie`, `secret`, `credential`, `accountnumber`, `bankaccountnumber`, `agency`, `checkdigit`) e o `Redact` recursivo. `AuditWriter` passa a usá-lo sem mudar comportamento: mesma lista e mesmo limite de 8000 caracteres. Os logs usam a lista-base mais as chaves exclusivas de log: `authorization`, `csrf`, `connectionstring`, `cpf`, `cnpj`. Assim toda chave sensível na auditoria também é sensível nos logs, como a spec exige, sem ampliar o que a auditoria redige hoje.

Limites: mensagem renderizada em 2 KB e valores string de propriedades em 1 KB, ambos com marcador `…[truncated]`. Propriedades ficam limitadas a 32 por evento e a profundidade 4. O `{OriginalFormat}` vira `messageTemplate`. Exceção: `exception.type` sempre; `exception.stackTrace` quando `IncludeStackTrace` for `true`. O padrão de `IncludeStackTrace` é `true` em Development/Staging e `false` nos demais ambientes, e um valor explícito na configuração prevalece. `Exception.Message` nunca é lida.

### 6. Configuração e registro

`MongoLoggingOptions` (seção `MongoLogging`, valores do documento de ancoragem) com validação via `IValidateOptions` + `ValidateOnStart`. A extensão `AddMongoApplicationLogging(this IHostApplicationBuilder builder)` em Infrastructure lê `MongoLogging:Enabled`. Com `false`, nada é registrado, nem o `MongoClient`. Com `true`, exige `ConnectionStrings:MongoLogging` e, se faltar, falha com a mesma forma de mensagem de `DatabaseConfiguration.ResolveConnectionString`, sem ecoar a string. Em seguida registra provider, writer e inicializador de índices. A chamada fica em `Program.cs`, ao lado de `AddFinancialDatabase`. `service.provider` vem de `Database:Provider`, `service.version` da versão informativa do assembly da API e `service.instance` de `Environment.MachineName`.

### 7. Índices idempotentes, sem bloquear a API

Um `IHostedService` de inicialização garante a coleção e os índices (`ttl_timestampUtc`, `ix_correlationId`, `ix_level_timestamp`, `ix_tenant_timestamp`) com `CreateMany` de definições idênticas, que é idempotente. Se o índice TTL já existir com outro `expireAfterSeconds`, o serviço tenta `collMod`. Se não tiver permissão, avisa no console e mantém o valor existente. Qualquer falha é registrada no console e **não** interrompe a API (diferente da validação de configuração, que interrompe). O documento leva `schemaVersion = 1`.

### 8. Infra local Docker

Exatamente como na seção 6 do documento de ancoragem: serviço `mongo` no perfil `mongo`, `MONGO_IMAGE` (versão 8.0) fixada por digest em `images.env` (digest resolvido na implementação, nunca inventado), porta `127.0.0.1:${MONGO_PORT:-57017}`, volume `mongo-data`, healthcheck por `ping` e `infra/mongo/init/01-logging.js`. O script cria a coleção, os índices, o papel `applicationLogWriter` (`insert`, `createIndex`, `listIndexes`, `createCollection` e `collMod`, só em `financeiro_logs.application_logs`) e os usuários `financeiro_log_writer` e `financeiro_log_reader` (`read`). `collMod` entra no papel para permitir o ajuste de retenção da decisão 7; ele não dá leitura nem remoção. Os usuários são criados em `financeiro_logs` (`authSource=financeiro_logs`). `database.sh` passa a aceitar `mongo`.

Para as variáveis obrigatórias com `:?`: se o Compose 5.7.1 exigir variáveis de serviços de perfis inativos, as senhas `MONGO_*` usam `:-` (vazio) no compose e o script de init falha explicitamente quando estiverem vazias. Assim `database.sh postgres` não quebra para quem ainda não preencheu as chaves do Mongo. A verificação é a tarefa 1.2.

### 9. Testes

- Unitários (sem banco) em `Financeiro.Infrastructure.IntegrationTests`, sem trait `Database`: sanitização, truncamento, política de exceção, lote por tamanho/tempo com sink falso, `TryWrite` não bloqueante com fila cheia, contagem de descartes, pausa/retomada, drenagem no shutdown, validação de opções.
- API (`Financeiro.Api.IntegrationTests`, que já usa `TestApi`): correlação válida/inválida, `ProblemDetails`, evento de conclusão em sucesso e erro com `durationMs`, escopo anônimo/autenticado. Usam um `ILoggerProvider` de captura em memória, sem MongoDB, e entram no padrão do projeto (com ou sem trait `Database`, conforme os testes vizinhos dependam de banco).
- MongoDB real: novo projeto `tests/Financeiro.Logging.IntegrationTests`, todos os testes com `[Trait("Category","Database")]` (excluídos de `Category!=Database`), configurados por `FINANCEIRO_TEST_MONGO_CONNECTION` (falha explícita se ausente), um database descartável `financeiro_logs_test_<guid>` por execução, removido ao final. Executados por um novo `scripts/test/mongo.sh`. Ficam fora de `provider.sh` para não exigir MongoDB de quem testa só o provider relacional. Esses testes usam um usuário com permissão nos databases de teste; os testes de privilégio do usuário `writer` usam o database real `financeiro_logs` do container local, só com inserções.

## Risks / Trade-offs

- [Perda de logs sob pressão ou indisponibilidade] → Aceita por design (*best-effort*); descartes contados e reportados no console; a trilha legal continua sendo `AuditRecord`.
- [`MongoDB.Driver` sem versão verificada para `net10.0` nem no cache local] → Tarefa dedicada confere compatibilidade e transitivos sob warnings-as-errors antes do restante; se falhar, parar e reavaliar com o usuário.
- [Validação de `X-Correlation-Id` muda o valor visto por clientes que mandam IDs fora do padrão] → Regra permissiva (128 chars, conjunto comum de GUID/ULID/traceparent-like), documentada no README; IDs gerados pelo frontend atual devem ser verificados.
- [Overhead do provider na thread da requisição] → Só montagem de documento e `TryWrite` O(1); medir p95 de `/health` e de um endpoint autenticado com destino ligado vs. desligado.
- [Extração da redação pode alterar a auditoria] → Refatoração com lista e limites idênticos; `AuditTests` e `AuditContractsTests` existentes precisam continuar verdes sem alteração.
- [Writer com `createIndex`/`collMod`] → Escopo limitado à coleção de logs; sem `find`/`remove`/`drop`; verificado por teste de privilégio.
- [Script de init só roda em volume vazio] → Documentado; mudanças posteriores exigem ajuste manual via `mongosh` ou recriação explícita do volume.

## Migration Plan

1. Mesclar com `MongoLogging:Enabled=false`: nenhum efeito em ambientes sem configuração, exceto a validação de correlação e o novo log de conclusão (console), que entram para todos.
2. Em desenvolvimento: `database.sh mongo`, User Secrets com a connection string do `writer`, `MongoLogging__Enabled=true`.
3. Rollback: desligar `MongoLogging:Enabled` (sem redeploy de código) ou reverter o commit. Não há migration relacional; a coleção no MongoDB pode permanecer e expira por TTL.

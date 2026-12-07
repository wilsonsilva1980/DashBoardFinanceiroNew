# Ancoragem arquitetural — Logs da aplicação no MongoDB

> Documento de ancoragem que orientou a implementação. **Implementado em 2026-12-07** pela change OpenSpec `add-mongodb-application-logging` (etapas 1 a 7 do plano da seção 7); veja a seção "Situação da implementação" logo abaixo. As demais seções preservam a investigação original.
> Data da investigação: 2026-12-06. Repositório: `DashBoardFinanceiroNew` (branch `develop`).
> Convenção: seções marcadas **[FATO]** foram verificadas no repositório/ambiente local; seções marcadas **[PROPOSTA]** são decisões arquiteturais sugeridas e dependem de aprovação.

---

## Situação da implementação (2026-12-07)

Branch `feat/add-mongodb-application-logging`. Change: `openspec/changes/add-mongodb-application-logging/` (spec da capacidade `application-logging`).

**Implementado**
- Infra local (seção 6): perfil `mongo` em `Projetos/infra/compose.yaml`, imagem `mongo:8.0.38` fixada por digest em `images.env`, `infra/mongo/init/01-logging.js`, `database.sh mongo` e chaves `MONGO_*` em `.env.example`.
- `ILoggerProvider` próprio em `Financeiro.Infrastructure/Logging/` (fila limitada, gravação em lote, retry com backoff, pausa crescente e retomada, drenagem no shutdown, inicializador idempotente de coleção e índices), registrado por `AddMongoApplicationLogging` em `Program.cs` e desligado por padrão.
- Redação compartilhada com a auditoria em `Financeiro.Infrastructure/Privacy/SensitiveDataRedactor.cs`; o `AuditWriter` mantém o comportamento.
- Pipeline: validação de `X-Correlation-Id`, evento `RequestCompleted` em `finally` com `durationMs`, e `RequestLogContext` com usuário, tenant e espaço.
- Testes: unitários em `Financeiro.Infrastructure.IntegrationTests/Logging`, de API em `Financeiro.Api.IntegrationTests`, e com MongoDB real em `tests/Financeiro.Logging.IntegrationTests` (`scripts/test/mongo.sh`).

**Decisões tomadas (dúvidas da seção 8)**
- 1: opcional, por `MongoLogging:Enabled` (padrão `false`).
- 2: `mongo:8.0.38` *standalone* no desenvolvimento; produção segue em aberto.
- 4: o tipo da exceção é sempre gravado; o *stack trace* só em Development e Staging ou com `IncludeStackTrace`; a mensagem da exceção nunca.
- 6: provider próprio, sem Serilog.
- 11: o `writer` tem `insert`, `createIndex`, `listIndexes`, `createCollection` e `collMod`, só na coleção de logs.
- 12: porta `57017` e container `financeiro-mongo-1`.

**Diferenças em relação ao desenho original**
- O Compose 5.7.1 exige variáveis `:?` mesmo com o perfil inativo. Por isso, as senhas `MONGO_*` usam `:-` no compose e são validadas por `database.sh mongo` e pelo script de init.
- As opções são validadas no registro, no mesmo padrão de `AddFinancialDatabase`, em vez de `IValidateOptions` com `ValidateOnStart`. A falha continua acontecendo na inicialização.
- Correções que já existiam antes desta mudança, encontradas pelos testes:
  - o `X-Correlation-Id` sumia das respostas de erro, porque o `UseExceptionHandler` limpa os cabeçalhos; agora ele é definido em `Response.OnStarting`;
  - o `traceId` do `ProblemDetails` vinha do `Activity.Id`; agora usa o identificador efetivo.

**Segue em aberto**
- Dúvidas 3, 5, 7, 8, 9 e 10 da seção 8.
- Os comandos do EF Core em nível `Information` (com os valores dos parâmetros mascarados como `'?'`) já iam para o console e agora também vão para o MongoDB quando o destino está ligado. Vale considerar `Logging:MongoDB:LogLevel:Microsoft.EntityFrameworkCore = Warning`.

---

## 1. Contexto e escopo verificado

### 1.1 Projeto **[FATO]**

SaaS multi-tenant de finanças (dívidas, obrigações, pagamentos, cartões, recorrências, viagens, dashboard, importação de planilhas). Todo o código fica em `Projetos/`.

| Item | Valor verificado | Fonte |
|---|---|---|
| SDK .NET | `10.0.403`, `rollForward: disable` | `Projetos/global.json` |
| Target framework | `net10.0` (todos os projetos) | `*.csproj` |
| Compilação | `Nullable`, `ImplicitUsings`, `TreatWarningsAsErrors`, `RestorePackagesWithLockFile`, `Deterministic` | `Projetos/Directory.Build.props` |
| Pacotes | Central Package Management (`ManagePackageVersionsCentrally`) + `packages.lock.json` por projeto (restore em `--locked-mode`) | `Projetos/Directory.Packages.props` |
| Banco relacional | PostgreSQL **ou** SQL Server (um por implantação) via EF Core `10.0.14` / Npgsql `10.0.3` | `Directory.Packages.props`, `DatabaseConfiguration.cs` |
| Frontend | React 19 + Vite + TypeScript (`Projetos/frontend`) | `CLAUDE.md` |

### 1.2 Camadas **[FATO]**

`Projetos/src`:

- `Financeiro.Domain` → entidades.
- `Financeiro.Application` → contratos/serviços por funcionalidade (Access, Accounts, Catalogs, Dashboard, Importacao, Obligations, Payments, Recurrences, Travel).
- `Financeiro.Infrastructure` → EF Core, Identity, ClosedXML. Pacotes: EF Core, EF SqlServer, Identity.EntityFrameworkCore, Npgsql EF, ClosedXML.
- `Financeiro.Api` → ASP.NET Core (`Microsoft.NET.Sdk.Web`), controllers e `Security/`.
- `Financeiro.Migrations.PostgreSql`, `Financeiro.Migrations.SqlServer`, `Financeiro.Migrator` (console).

Testes (`Projetos/tests`): `Api.IntegrationTests`, `Application.Tests`, `Architecture.Tests`, `Domain.Tests`, `Infrastructure.IntegrationTests`, `Migrations.Tests`, `fixtures`.

**Restrição arquitetural verificada:** `tests/Financeiro.Architecture.Tests/DependencyTests.cs` exige que `Domain` e `Application` **não tenham `ProjectReference` para Infrastructure/Api, nem `FrameworkReference`, nem `PackageReference`**. Consequência direta: o driver do MongoDB e até `Microsoft.Extensions.Logging.Abstractions` **não podem** ser referenciados em Domain/Application sem alterar esse teste.

### 1.3 Escopo desta ancoragem

Logs **operacionais/técnicos** da aplicação (requisições HTTP, falhas, eventos de importação, migrator) gravados no MongoDB. **Fora de escopo:** a trilha de **auditoria de negócio**, que já existe em tabela relacional (ver 2.3) e deve permanecer lá.

---

## 2. Diagnóstico do estado atual

### 2.1 Como o logging funciona hoje **[FATO]**

- **Provedor:** apenas o `ILogger` padrão do ASP.NET Core (console). Não há Serilog, NLog, OpenTelemetry nem qualquer sink customizado: busca por `Serilog|NLog|Mongo|OpenTelemetry` em `src`, `tests` e `Directory.Packages.props` não retornou nada além de ocorrências de `CorrelationId`/`ILogger`.
- **Configuração:** somente a seção `Logging:LogLevel` em `appsettings.json` / `appsettings.Development.json` (`Default: Information`, `Microsoft.AspNetCore: Warning`).
- **Pontos de log existentes (únicos no código de aplicação):**
  - `src/Financeiro.Api/Security/CorrelationMiddleware.cs` — `LogInformation("Request completed with {StatusCode} {Method} {Path}")` por requisição, dentro de um `BeginScope` com `CorrelationId`, `TraceId`, `RequestPath`.
  - `src/Financeiro.Api/Security/ApiExceptionHandler.cs` — `LogWarning("Request failed with {ExceptionType} {StatusCode} {CorrelationId} {Path}")`. Comentário no código proíbe logar payloads, parâmetros SQL, cookies, senhas, identificadores de conta e mensagens de exceção.
  - `src/Financeiro.Migrator/Program.cs` — `Console.WriteLine/Error.WriteLine` (não usa `ILogger`).
- **Camadas de serviço sem log:** `ImportService`, `PaymentService`, `AgreementService`, `HistoricalSettlementService`, `ObligationService`, `OnboardingService`, `AccessManagementService` etc. **não injetam `ILogger`**.
- **Correlation ID:** `CorrelationMiddleware` aceita `X-Correlation-Id` recebido (sem validar tamanho/formato) ou usa `context.TraceIdentifier`; sobrescreve `TraceIdentifier`, devolve o header na resposta; `ProblemDetails` expõe `traceId` e `correlationId`. `HttpRequestActor.CorrelationId` lê `TraceIdentifier`.
- **Ordem do pipeline (`Program.cs`):** `CorrelationMiddleware` → `UseExceptionHandler` → `UseStatusCodePages` → (Swagger/OpenAPI em Development) → `UseAuthentication` → `FinancialContextMiddleware` → `UseAuthorization` → `/health` → `MapControllers`.
- **Health check:** `/health` existe (`AddHealthChecks()` sem verificações customizadas).
- **Processamento em segundo plano:** nenhuma ocorrência de `BackgroundService`, `IHostedService`, `Channel<>` ou `Task.Run` em `src`.
- **Frontend:** nenhum `console.*`/telemetria de erro encontrado em `frontend/src` além do uso de `correlationId` na tela de auditoria.

### 2.2 Infraestrutura e MongoDB **[FATO]**

- **Não existe MongoDB configurado:** nenhum container/imagem/volume Mongo no Docker local, nenhuma porta `27017` em escuta, nenhuma variável de ambiente `MONGO*`, nenhuma menção a Mongo em `Projetos/`, `docs/`, `Guia/`, `openspec/` nem nos projetos irmãos (`CodexIA001`, `CodexIA002`, `CodexIA003`, `Copilot`, `OpenCodeIA001`). O pacote `MongoDB.Driver` não está em `Directory.Packages.props` nem no cache NuGet local (`~/.nuget/packages`).
- **Compose existente** (`Projetos/infra/compose.yaml`, projeto `financeiro`): perfis `postgres` e `sqlserver` apenas; portas ligadas a `127.0.0.1` (`55432` e `51433`, sobrescrevíveis por `POSTGRES_PORT`/`SQLSERVER_PORT`); volumes nomeados; `healthcheck`; imagens fixadas por digest em `Projetos/infra/images.env`; senhas via `Projetos/infra/.env` (ignorado pelo git; criado a partir de `.env.example`).
- **Script de subida:** `Projetos/scripts/dev/database.sh postgres|sqlserver` — aceita só esses dois valores (conforme `CLAUDE.md`).
- **Ferramenta de desenvolvimento disponível no ambiente do agente:** há um servidor MCP do MongoDB habilitado na sessão do Claude Code. Isso é ferramenta de apoio, **não** infraestrutura da aplicação.

### 2.3 Auditoria de negócio (já existente — não confundir com logs) **[FATO]**

- Entidade `Financeiro.Domain/Entities/AuditRecord.cs` (`TenantId`, `SpaceId`, `UserId`, `Action`, `Entity`, `EntityId`, `Instant`, `CorrelationId`, `ChangesJson`).
- Escrita via `IAuditWriter` (`Application/Access/AuditContracts.cs`) implementado por `Infrastructure/Access/AuditWriter.cs`, que já faz **redação** de chaves sensíveis (`password`, `passwd`, `token`, `cookie`, `secret`, `credential`, `accountnumber`, `bankaccountnumber`, `agency`, `checkdigit` → `"[REDACTED]"`) e limita `ChangesJson` a 8000 caracteres.
- Consumida por `OnboardingService`, `AccessManagementService`, `ObligationService`, `PaymentService`, `HistoricalSettlementService`, `AgreementService`, `ImportService`; consultada por `AuditController`/`AuditQueryService` e pela tela `features/audit/AuditPage.tsx`.
- O `CorrelationId` já é o elo comum: permite cruzar auditoria (relacional) com logs técnicos (Mongo).

### 2.4 Lacunas identificadas **[FATO derivado do código]**

1. **Sem destino durável/consultável** para logs: só console.
2. **Escopo de log incompleto:** o `BeginScope` do `CorrelationMiddleware` roda antes de autenticação/`FinancialContextMiddleware`, então **não carrega `UserId`, `TenantId`, `SpaceId`** (esses só existem depois, em `FinancialScope`).
3. **Correlation ID não validado:** valor do header é aceito como veio (tamanho/caracteres arbitrários) → risco de *log injection* e de alta cardinalidade/índice inflado.
4. **Log de requisição só no caminho feliz do middleware:** se uma exceção escapar do handler, a linha "Request completed" não é emitida (não está em `finally`). Não há duração (latência) registrada.
5. **Serviços críticos sem log** (importação em etapas, pagamentos, liquidações, acordos): falhas só aparecem via `ApiExceptionHandler` e sem contexto de negócio.
6. **Migrator** usa `Console` direto, sem estrutura nem correlação.
7. **Redação de dados sensíveis existe só na auditoria** (`AuditWriter.Redact`); não há equivalente reutilizável para logs.
8. **Segredos de desenvolvimento versionados:** `Projetos/src/Financeiro.Api/appsettings.Development.json` está rastreado no git e contém connection strings com senhas de dev (Postgres e SQL Server). Qualquer connection string Mongo **não** deve seguir esse padrão.
9. **Divergência de documentação:** `CLAUDE.md` cita `.github/workflows/financeiro-ci.yml`, mas `.github/workflows/` contém apenas `copilot-setup-steps.yml`. Não há pipeline de CI do projeto verificável localmente.

---

## 3. Decisões de arquitetura e design de logs **[PROPOSTA]**

### 3.1 Princípio

O Mongo é **destino secundário e best-effort** dos logs. O console (`ILogger` padrão) continua sendo o destino primário e a fonte de verdade operacional; falha do Mongo **nunca** afeta requisição, transação financeira ou migração.

### 3.2 Estratégia de integração com a stack existente

Opção recomendada: **um `ILoggerProvider` próprio**, em `Financeiro.Infrastructure`, que alimenta um `Channel<LogEntry>` limitado, drenado por um `BackgroundService` que grava em lote com `InsertManyAsync`.

Justificativa:
- Reaproveita os 3 pontos de log atuais sem reescrevê-los e o ecossistema `ILogger<T>` já usado.
- Não adiciona dependência de Serilog (stack hoje é 100% Microsoft + libs mínimas; lock files e `--locked-mode` tornam cada pacote novo um custo explícito).
- Respeita a regra de camadas: o driver `MongoDB.Driver` fica **só em Infrastructure**; Api apenas registra via extensão (`AddMongoApplicationLogging(configuration)`), no mesmo estilo de `AddFinancialDatabase`.
- Alternativa avaliada: sink Serilog para MongoDB — menos código próprio, porém introduz Serilog como segunda abstração de logging, reconfigura o pipeline e exigiria validar compatibilidade com .NET 10; só vale se houver decisão de adotar Serilog como padrão.

Pontos do desenho:
- **Escrita assíncrona e não bloqueante:** `Channel.CreateBounded<LogEntry>(capacity, FullMode = DropWrite)`; `TryWrite` no thread da requisição (O(1), sem I/O).
- **Lote:** flush por tamanho (ex.: 100 docs) **ou** tempo (ex.: 2 s); `InsertManyAsync(..., IsOrdered = false)`.
- **Flush no shutdown:** drenagem com timeout curto em `StopAsync`.
- **Abstração de domínio:** como `Application` não pode ter pacotes, qualquer necessidade de logar a partir de serviços de Application deve usar interface própria definida lá (sem `Microsoft.Extensions.Logging`) **ou** manter logs nos serviços de Infrastructure (que já são onde estão `ImportService`, `PaymentService` etc.). Recomendação: logar na Infrastructure/Api, sem alterar o `DependencyTests`.

### 3.3 Modelo de documento (coleção `application_logs`)

| Campo | Tipo | Obrigatório | Observação |
|---|---|---|---|
| `_id` | `ObjectId` | sim | gerado pelo driver |
| `timestampUtc` | `Date` (UTC) | sim | momento do evento (não da gravação) |
| `level` | string | sim | `Trace\|Debug\|Information\|Warning\|Error\|Critical` |
| `category` | string | sim | categoria do `ILogger` |
| `eventId` | int / `eventName` string | não | |
| `messageTemplate` | string | sim | template **sem** valores interpolados |
| `message` | string | sim | mensagem já sanitizada (truncar, ex.: 2 KB) |
| `properties` | objeto | não | pares chave/valor estruturados, **após** redação; profundidade e tamanho limitados |
| `correlationId` | string | sim em requisição | validado (ver 3.6) |
| `traceId` | string | não | |
| `request` | `{ method, path, statusCode, durationMs }` | em requisição | `path` sem query string |
| `scope` | `{ tenantId, spaceId, userId, sessionId? }` | quando autenticado | IDs opacos (GUID); nunca e-mail/nome |
| `exception` | `{ type, message?, stackTrace? }` | em erro | ver política abaixo |
| `service` | `{ name, version, environment, provider, instance }` | sim | `provider` = `PostgreSql\|SqlServer` |
| `schemaVersion` | int | sim | permite evolução |

Política de exceção: o código atual **proíbe logar mensagens de exceção** (podem conter parâmetros SQL/dados). Proposta: gravar `type` sempre; `stackTrace` apenas em `Development`/`Staging` ou com flag explícita; `message` de exceção **omitida por padrão**. Qualquer relaxamento deve ser decisão explícita (ver seção 8).

### 3.4 Resiliência e fallback

- **Mongo indisponível/lento:** o `TryWrite` nunca bloqueia; com canal cheio, descarta o mais novo e incrementa um contador (`droppedCount`), reportado periodicamente **no console** (rate-limited).
- **Timeouts curtos** no driver (`ServerSelectionTimeout`, `ConnectTimeout`, `SocketTimeout`, `WaitQueueTimeout` na casa de 1–3 s) e **`MaxPoolSize` pequeno** para não competir com a API.
- **Retry com backoff exponencial limitado** no worker de gravação; após N falhas, **circuit breaker** (pausa) e o lote é descartado e contabilizado (não acumula memória).
- **Nunca** propagar exceção do provider para o chamador; exceções internas do provider vão para `Console.Error` com limitação de frequência (sem recursão de log: o provider ignora a própria categoria).
- **Fallback:** o console continua ativo sempre; arquivo local rotativo é opcional e só se houver necessidade de retenção durante indisponibilidade prolongada (decisão em aberto).
- **Startup:** falta/erro de configuração Mongo com a feature habilitada falha rápido (validação de opções); com a feature **desabilitada**, nada é registrado.
- **Health:** opcionalmente expor o estado do sink (conectado/degradado, `droppedCount`) em verificação **não bloqueante** — o `/health` principal não deve ficar `Unhealthy` por causa do log.

### 3.5 Segurança, governança e retenção

- **Sanitização obrigatória antes de enfileirar:** reutilizar a lista de nomes sensíveis do `AuditWriter` (`password`, `token`, `cookie`, `secret`, `credential`, `accountnumber`, `bankaccountnumber`, `agency`, `checkdigit`) extraindo para um componente compartilhado em Infrastructure (evitar duas listas divergentes), e adicionar `authorization`, `csrf`, `connectionstring`, `email` (decisão em aberto), `document/cpf/cnpj`.
- **Nunca logar:** corpo de requisição/resposta, cookies, headers `Authorization`/`X-CSRF-TOKEN`, parâmetros SQL, conteúdo de planilhas, identificadores bancários literais (alinhado ao `CLAUDE.md`).
- **Níveis por ambiente:** Development `Information` (Mongo opcional), Staging `Information`, Production `Warning` + eventos de requisição `Information` amostrados (decisão em aberto). `Microsoft.AspNetCore: Warning` permanece.
- **Autenticação Mongo:** usuário dedicado com permissão de escrita (`insert`) **apenas** na coleção de logs; um usuário de leitura separado para consulta. TLS em Staging/Production.
- **Segregação de ambientes:** um database por ambiente (ex.: `financeiro_logs_dev`, `_staging`, `_prod`) — ou deployment separado em produção; coleção única `application_logs` por database.
- **Índices:**
  - TTL em `timestampUtc` (`expireAfterSeconds`, ex.: 30 dias em Development/Staging, valor de produção a definir);
  - `{ correlationId: 1 }`;
  - `{ level: 1, timestampUtc: -1 }`;
  - `{ "scope.tenantId": 1, timestampUtc: -1 }`.
  - Criar índices por rotina idempotente de inicialização/migração do próprio sink (o `Financeiro.Migrator` é específico de EF/relacional e não deve ser misturado).
- **Tamanho:** considerar coleção *capped* **ou** TTL (não ambos); recomendação inicial: TTL, por permitir retenção por tempo e consultas por nível.
- **Multi-tenant:** logs com `scope.tenantId` pertencem ao tenant; qualquer tela/API de consulta futura deve filtrar por tenant/espaço e permissão — **nenhuma consulta de logs é proposta nesta fase**.
- **LGPD:** logs não devem conter dados pessoais; definir política de retenção compatível antes de produção.

---

## 4. Pontos de ancoragem no código (Code Anchors) **[FATO + justificativa]**

| Âncora | Arquivo | Uso proposto |
|---|---|---|
| Registro de serviços | `Projetos/src/Financeiro.Api/Program.cs` (linhas ~24–26, junto de `AddFinancialDatabase`/`AddFinancialSecurity`) | Chamar `builder.Services.AddMongoApplicationLogging(builder.Configuration)` e `builder.Logging.AddProvider(...)` |
| Padrão de extensão de DI | `Projetos/src/Financeiro.Infrastructure/Persistence/DatabaseConfiguration.cs` | Modelo para a nova extensão (`IConfiguration` → validação → registro), com o mesmo estilo de mensagens de erro |
| Correlação | `Projetos/src/Financeiro.Api/Security/CorrelationMiddleware.cs` | Validar/limitar `X-Correlation-Id`; adicionar duração (`Stopwatch`) e mover o log para `finally`; fonte do `correlationId`/`traceId` |
| Erros | `Projetos/src/Financeiro.Api/Security/ApiExceptionHandler.cs` | Já loga tipo/status/correlação sem mensagem; é o ponto onde incluir `exception.type` estruturado (e stack condicional) |
| Contexto autenticado | `Projetos/src/Financeiro.Api/Security/FinancialContextMiddleware.cs` e `Infrastructure/Access/ScopeResolver.cs` / `FinancialScope` | Enriquecer o escopo de log com `tenantId`/`spaceId`/`userId` depois da resolução (novo `BeginScope` ou `ILogScopeEnricher`) |
| Identidade da requisição | `Projetos/src/Financeiro.Api/Security/HttpRequestActor.cs` (`IRequestActor`) | Fonte de `UserId`/`CorrelationId` já abstraída |
| Redação | `Projetos/src/Financeiro.Infrastructure/Access/AuditWriter.cs` (`SensitiveNames`, `Redact`) | Extrair para helper compartilhado e reutilizar nos logs |
| Serviços com valor operacional | `Infrastructure/Importacao/ImportService.cs`, `Payments/*`, `Obligations/ObligationService.cs`, `Access/*` | Futuros logs de eventos de negócio **sem payload** (início/fim/falha de etapa, contagens, durações) — todos já estão na Infrastructure |
| Migrator | `Projetos/src/Financeiro.Migrator/Program.cs` | Fora do escopo inicial (mantém `Console`); candidato a fase posterior |
| Compose/infra | `Projetos/infra/compose.yaml`, `infra/images.env`, `scripts/dev/database.sh` | Adicionar perfil `mongo` seguindo o mesmo padrão (imagem fixada por digest, porta em `127.0.0.1`, volume nomeado, healthcheck, senha via `.env`); detalhes na seção 6 |
| Inicialização do Mongo | `Projetos/infra/mongo/init/01-logging.js` (novo) | Usuários `writer`/`reader`, coleção e índices na primeira subida do volume (6.4) |
| Restrição de camadas | `Projetos/tests/Financeiro.Architecture.Tests/DependencyTests.cs` | Deve continuar passando: nenhum pacote em Domain/Application |
| Pacotes | `Projetos/Directory.Packages.props` + `src/Financeiro.Infrastructure/Financeiro.Infrastructure.csproj` | Adicionar `MongoDB.Driver` (versão a definir/verificar compatibilidade com `net10.0`) e regenerar `packages.lock.json` |

---

## 5. Configuração e variáveis de ambiente **[PROPOSTA]**

Nenhuma chave de Mongo existe hoje. Seguir o padrão do projeto (`appsettings` + variáveis `__`, como `ConnectionStrings__PostgreSql`):

```jsonc
// appsettings.json (SEM segredos; feature desabilitada por padrão)
{
  "MongoLogging": {
    "Enabled": false,
    "DatabaseName": "financeiro_logs",
    "CollectionName": "application_logs",
    "MinimumLevel": "Information",
    "QueueCapacity": 10000,
    "BatchSize": 100,
    "FlushIntervalSeconds": 2,
    "ServerSelectionTimeoutMs": 2000,
    "ConnectTimeoutMs": 2000,
    "SocketTimeoutMs": 3000,
    "MaxPoolSize": 5,
    "RetentionDays": 30,
    "IncludeStackTrace": false
  }
}
```

| Chave | Onde definir | Observação |
|---|---|---|
| `ConnectionStrings:MongoLogging` (env `ConnectionStrings__MongoLogging`) | User Secrets (Development), variável de ambiente/secret manager (Staging/Production) | **Nunca** em arquivo versionado — ao contrário do que ocorre hoje com `appsettings.Development.json` |
| `MongoLogging:Enabled` (env `MongoLogging__Enabled`) | `appsettings.*` / env | `false` no padrão; ligar por ambiente |
| `MONGO_PORT`, `MONGO_ROOT_PASSWORD`, `MONGO_LOG_WRITER_PASSWORD`, `MONGO_LOG_READER_PASSWORD`, `MONGO_LOG_RETENTION_DAYS`, `MONGO_IMAGE` | `Projetos/infra/.env` (não versionado) e `images.env` | Mesmo padrão de `POSTGRES_*`; criar `MONGO_*` em `.env.example` (ver 6.5) |

Exemplo seguro de connection string (placeholder): `mongodb://<usuario>:<senha>@localhost:<porta>/financeiro_logs?authSource=admin`.

Validação: classe de opções com `ValidateOnStart` — se `Enabled=true` e connection string ausente → falha de inicialização com mensagem clara; se `Enabled=false` → provider não é registrado. Reaproveitar o estilo de erro de `DatabaseConfiguration.ResolveConnectionString`.

---

## 6. MongoDB via Docker (ambiente local) **[PROPOSTA]**

O MongoDB de desenvolvimento roda em container, no **mesmo** `Projetos/infra/compose.yaml` (projeto `financeiro`), como um terceiro perfil (`mongo`) que segue exatamente o padrão já usado por `postgres` e `sqlserver`. Nada abaixo existe ainda; é o desenho a ser implementado na etapa 1 do plano (seção 7).

### 6.1 Premissas verificadas no ambiente **[FATO]**

| Item | Valor |
|---|---|
| Docker Compose | `5.7.1` (suporta `profiles`, `--wait` e `healthcheck`, já usados pelo `database.sh`) |
| Porta proposta `57017` | livre no host em 2026-12-07 (segue a convenção `5xxxx` de `55432`/`51433`) |
| User Secrets na API | `Financeiro.Api.csproj` já tem `UserSecretsId`, então a connection string do Mongo pode ficar fora de arquivos versionados sem alterar o projeto |
| Relação com os bancos relacionais | o `database.sh` sobe só o serviço pedido (`up -d --wait <serviço>`), logo o Mongo **coexiste** com o provider relacional ativo; a regra "um provider por vez" vale apenas para Postgres/SQL Server |

### 6.2 Serviço no `compose.yaml`

```yaml
  mongo:
    image: ${MONGO_IMAGE:?Load infra/images.env}
    profiles: [mongo]
    environment:
      MONGO_INITDB_ROOT_USERNAME: financeiro_admin
      MONGO_INITDB_ROOT_PASSWORD: ${MONGO_ROOT_PASSWORD:?Set MONGO_ROOT_PASSWORD}
      MONGO_INITDB_DATABASE: financeiro_logs
      # Consumidas apenas pelo script de inicialização (6.4)
      MONGO_LOG_WRITER_PASSWORD: ${MONGO_LOG_WRITER_PASSWORD:?Set MONGO_LOG_WRITER_PASSWORD}
      MONGO_LOG_READER_PASSWORD: ${MONGO_LOG_READER_PASSWORD:?Set MONGO_LOG_READER_PASSWORD}
      MONGO_LOG_RETENTION_DAYS: ${MONGO_LOG_RETENTION_DAYS:-30}
    ports: ["127.0.0.1:${MONGO_PORT:-57017}:27017"]
    volumes:
      - mongo-data:/data/db
      - ./mongo/init:/docker-entrypoint-initdb.d:ro
    healthcheck:
      test: [CMD, mongosh, --quiet, --eval, "quit(db.adminCommand('ping').ok ? 0 : 1)"]
      interval: 5s
      timeout: 5s
      retries: 30
      start_period: 20s

volumes:
  # ...volumes existentes
  mongo-data:
```

Decisões embutidas:
- **Porta só em `127.0.0.1`**, como os demais serviços; nunca `0.0.0.0`.
- **Autenticação sempre ligada** (definir `MONGO_INITDB_ROOT_*` ativa `--auth` na imagem oficial). O usuário root existe só para administração local; a API **não** o usa.
- **Volume nomeado** `mongo-data`; trocar de provider relacional ou reiniciar o container não apaga logs.
- **Healthcheck com `ping`**, que não exige autenticação; o `--wait` do `database.sh` passa a funcionar para o Mongo sem mudança.
- **Standalone** em desenvolvimento (sem *replica set*): o sink só faz `insertMany`, não precisa de transações nem *change streams*. Produção é decisão em aberto (seção 8, dúvida 2).

### 6.3 Imagem fixada por digest (`Projetos/infra/images.env`)

```bash
MONGO_IMAGE=mongo:8.0.38@sha256:9441accde1ef1963cd2c03f8b375d0e68fd0eec1ee087fb5735a4a688023e4f4
```

Resolvido em 2026-12-07 (a tag `8.0` e a `8.0.38` apontam para o mesmo digest). Na investigação original, o digest ainda não tinha sido resolvido. Na implementação, obtê-lo com `docker buildx imagetools inspect mongo:8.0` (ou `docker pull mongo:8.0 && docker image inspect --format '{{index .RepoDigests 0}}' mongo:8.0`) e registrar a versão exata, como já é feito para `postgres:17.7` e `mssql/server:2022-CU22`. A versão principal (8.0) depende da confirmação da dúvida 2.

### 6.4 Usuários e índices na inicialização (`Projetos/infra/mongo/init/01-logging.js`)

A imagem oficial executa os scripts de `/docker-entrypoint-initdb.d` **uma única vez**, quando o volume está vazio, com o usuário root e sobre `MONGO_INITDB_DATABASE`. O script cria o mínimo de privilégio descrito em 3.5:

```javascript
// Executado pelo mongosh da imagem oficial apenas na primeira inicialização do volume.
const logs = db.getSiblingDB("financeiro_logs");
const retentionDays = parseInt(process.env.MONGO_LOG_RETENTION_DAYS ?? "30", 10);

logs.createCollection("application_logs");

logs.createRole({
  role: "applicationLogWriter",
  privileges: [{
    resource: { db: "financeiro_logs", collection: "application_logs" },
    actions: ["insert", "createIndex", "listIndexes", "createCollection"]
  }],
  roles: []
});

logs.createUser({
  user: "financeiro_log_writer",
  pwd: process.env.MONGO_LOG_WRITER_PASSWORD,
  roles: ["applicationLogWriter"]
});

logs.createUser({
  user: "financeiro_log_reader",
  pwd: process.env.MONGO_LOG_READER_PASSWORD,
  roles: [{ role: "read", db: "financeiro_logs" }]
});

const col = logs.getCollection("application_logs");
col.createIndex({ timestampUtc: 1 }, { name: "ttl_timestampUtc", expireAfterSeconds: retentionDays * 86400 });
col.createIndex({ correlationId: 1 }, { name: "ix_correlationId" });
col.createIndex({ level: 1, timestampUtc: -1 }, { name: "ix_level_timestamp" });
col.createIndex({ "scope.tenantId": 1, timestampUtc: -1 }, { name: "ix_tenant_timestamp" });
```

Observações:
- O `writer` recebe `createIndex`/`listIndexes`/`createCollection` **só na coleção de logs** para que a rotina idempotente do sink (3.5) funcione também em ambientes sem esse script. Se preferirem privilégio mínimo estrito (`insert` apenas), os índices passam a ser responsabilidade exclusiva do script/rotina administrativa — decisão registrada na seção 8.
- Senhas chegam por variável de ambiente; o script não contém segredos e pode ser versionado.
- Mudar o script **não** afeta um volume já inicializado. Para reaplicar em dev, ajustar usuários/índices manualmente via `mongosh` (6.6); recriar o volume só por decisão explícita, pois apaga os logs locais.

### 6.5 Variáveis em `Projetos/infra/.env.example`

```bash
MONGO_PORT=57017
MONGO_ROOT_PASSWORD=
MONGO_LOG_WRITER_PASSWORD=
MONGO_LOG_READER_PASSWORD=
MONGO_LOG_RETENTION_DAYS=30
```

Como `compose.yaml` usa `:?` nas senhas, quem já tem `Projetos/infra/.env` precisa acrescentar essas chaves (com valores locais únicos) antes de subir o perfil `mongo`. Avaliar na implementação se o Compose exige as variáveis de serviços de perfis inativos; se exigir, Postgres/SQL Server também passariam a falhar sem elas, o que deve ser coberto no critério de aceite da etapa 1.

### 6.6 Operação local

| Ação | Comando (a partir da raiz do repositório) |
|---|---|
| Subir o Mongo | `bash Projetos/scripts/dev/database.sh mongo` (o `case` do script passa a aceitar `postgres\|sqlserver\|mongo`) |
| Subir junto com o relacional | `bash Projetos/scripts/dev/database.sh postgres && bash Projetos/scripts/dev/database.sh mongo` |
| Estado / logs do container | `docker compose -f Projetos/infra/compose.yaml --env-file Projetos/infra/images.env --env-file Projetos/infra/.env --profile mongo ps` / `... logs mongo` |
| Shell administrativo | `docker exec -it financeiro-mongo-1 mongosh -u financeiro_log_reader -p --authenticationDatabase financeiro_logs financeiro_logs` (senha pedida no prompt, nunca na linha de comando) |
| Parar sem perder dados | `docker stop financeiro-mongo-1` (nunca `down -v` / `docker volume rm` para trocar de ambiente) |

Configuração da API em Development (User Secrets, fora do git):

```bash
cd Projetos
dotnet user-secrets set "ConnectionStrings:MongoLogging" \
  "mongodb://financeiro_log_writer:<senha>@localhost:57017/financeiro_logs?authSource=financeiro_logs" \
  --project src/Financeiro.Api
MongoLogging__Enabled=true dotnet run --project src/Financeiro.Api --launch-profile https
```

`authSource=financeiro_logs` porque os usuários de aplicação são criados nesse database (diferente do exemplo genérico da seção 5, que usa `admin`). O servidor MCP do MongoDB da sessão do Claude Code pode ser apontado para a mesma porta com o usuário **reader**, apenas para inspeção durante o desenvolvimento.

### 6.7 Testes e CI

- Testes de integração do sink usam o mesmo container, com variável própria (proposta: `FINANCEIRO_TEST_MONGO_CONNECTION`), e **falham explicitamente** se ela faltar, como os testes `Category=Database` atuais.
- Cada execução usa um database descartável (ex.: `financeiro_logs_test_<guid>`) removido ao final, para não depender nem poluir `financeiro_logs`. Isso exige um usuário de teste com permissão sobre esses databases, distinto do `writer`.
- No CI, o mesmo `MONGO_IMAGE` fixado por digest deve ser usado como *service container* (pendente da dúvida 8 sobre onde vive o pipeline).

---

## 7. Plano de implementação incremental e critérios de aceite **[PROPOSTA]**

| # | Etapa | Critério de aceite (testável) |
|---|---|---|
| 0 | **Decisões em aberto** (seção 8) respondidas | Registro das decisões (ex.: change OpenSpec em `openspec/changes/*`, conforme o fluxo do projeto) |
| 1 | **Infra local (seção 6):** perfil `mongo` no compose, imagem por digest em `images.env`, script `infra/mongo/init/01-logging.js`, extensão do `database.sh` + `.env.example` | `bash Projetos/scripts/dev/database.sh mongo` sobe container saudável; porta só em `127.0.0.1`; login como `writer` consegue inserir e não consegue ler/remover; `reader` só lê; índices e TTL presentes (`getIndexes()`); sem volumes apagados; Postgres/SQL Server continuam subindo com e sem o Mongo ativo |
| 2 | **Pacote e opções:** `MongoDB.Driver` central + `MongoLoggingOptions` validadas | `dotnet restore --locked-mode` e build Release OK; `Architecture.Tests` passam; feature desabilitada ⇒ nenhuma conexão tentada |
| 3 | **Modelo e sanitização:** `LogEntry`, mapeamento BSON, helper de redação compartilhado (refatorando `AuditWriter` sem mudar comportamento) | Testes unitários: chaves sensíveis redigidas em qualquer profundidade; truncamento; `AuditTests` existentes continuam verdes |
| 4 | **Provider + canal + worker em lote** | Teste unitário com *sink* falso: lote por tamanho e por tempo; `TryWrite` não bloqueia com canal cheio; contador de descartes |
| 5 | **Resiliência** | Teste com Mongo indisponível (porta fechada): requisições HTTP seguem com a mesma latência-alvo e código de resposta; sem exceção propagada; circuit breaker abre/fecha |
| 6 | **Integração Mongo real** (teste `[Trait("Category","Database")]`-like, com variável de ambiente própria; falha explícita se faltar configuração, igual ao padrão do repo) | Documento gravado com todos os campos obrigatórios; índices e TTL criados de forma idempotente (verificar via `listIndexes`) |
| 7 | **Enriquecimento do pipeline:** validação do `X-Correlation-Id`, duração, `finally`, escopo com tenant/espaço/usuário | Teste de integração (`Api.IntegrationTests`) cobrindo: header inválido/longo substituído; log de requisição com `durationMs`; `scope` preenchido após login e vazio antes |
| 8 | **Logs de eventos de negócio** (importação, pagamentos) sem payload | Revisão manual + teste que falha se `properties` contiver chaves da lista sensível; nenhum conteúdo de planilha |
| 9 | **Operação:** documentar em `Projetos/README.md`/`docs/`, alertas de `droppedCount` | Documento atualizado; checklist de retenção/LGPD aprovado |

Critérios transversais: `dotnet format --verify-no-changes`, build com warnings-as-errors, `dotnet test --filter 'Category!=Database'` verdes; overhead medido (p95 de requisição com sink ligado vs. desligado dentro do limite acordado); nenhum segredo em arquivo versionado.

---

## 8. Riscos, trade-offs e dúvidas em aberto

**Riscos / trade-offs**
- **Duplicidade de destino:** logs em console + Mongo aumentam custo e superfície de dados; perda de logs sob pressão é aceita por design (best-effort) — não usar este sink como trilha legal (para isso existe `AuditRecord`).
- **Provider próprio vs. Serilog:** menos dependências, porém mais código para manter (lote, retry, flush). Serilog reduziria código, mas muda o padrão de logging do projeto.
- **Um banco a mais por implantação:** hoje cada implantação usa exatamente um provider relacional; acrescentar Mongo é a primeira dependência de infraestrutura adicional.
- **Custo de índices/TTL:** TTL baixo reduz custo, mas dificulta investigação de incidentes tardios.
- **Compatibilidade do driver:** `MongoDB.Driver` precisa ser verificado para `net10.0` e para o modo `--locked-mode` (não há driver no cache local).
- **Segredos versionados:** `appsettings.Development.json` com senhas de dev rastreado no git é um risco preexistente que não deve ser replicado para o Mongo.

**Dúvidas em aberto (exigem confirmação)**
1. Mongo será **obrigatório** em algum ambiente ou sempre opcional (feature flag)?
2. Qual versão/imagem do MongoDB e se será *standalone* (dev) ou *replica set* (produção)?
3. Retenção desejada por ambiente e requisitos de LGPD (o `userId`/`tenantId` nos logs é aceitável?).
4. Pode-se gravar `stackTrace` e/ou `exception.message`? (hoje é proibido logar mensagem de exceção.)
5. Logs de **todas** as requisições `Information` em produção ou amostragem/apenas erros?
6. Serilog como padrão futuro ou provider próprio?
7. Haverá **consulta** de logs (tela/API)? Se sim, exige modelo de permissão por tenant/espaço e novo fluxo de autorização.
8. Onde vive o CI (`financeiro-ci.yml` citado no `CLAUDE.md` não existe em `.github/workflows/`)? O teste de integração com Mongo precisa de serviço no pipeline.
9. Migrator e frontend entram no escopo (logs de migração, erros do cliente)?
10. O arquivo `appsettings.Development.json` com credenciais deve ser tratado (mover para User Secrets) antes ou junto desta mudança?
11. O usuário `writer` pode ter `createIndex`/`createCollection` na coleção de logs (para o sink criar índices sozinho) ou deve ter só `insert`, deixando índices a cargo de rotina administrativa? (ver 6.4)
12. A porta local `57017` e o nome de container `financeiro-mongo-1` são aceitáveis?

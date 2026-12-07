# Tasks

## 1. MongoDB local via Docker

- [x] 1.1 Resolver o digest de `mongo:8.0` (`docker buildx imagetools inspect mongo:8.0`) e registrar `MONGO_IMAGE` em `Projetos/infra/images.env`; verificar com `docker pull` do valor exato registrado.
- [x] 1.2 Adicionar o serviço `mongo` (perfil `mongo`, porta `127.0.0.1:${MONGO_PORT:-57017}`, volume `mongo-data`, healthcheck por `ping`, montagem de `./mongo/init`) em `compose.yaml` e as chaves `MONGO_*` em `.env.example`; verificar se o Compose 5.7.1 exige variáveis de perfis inativos e, se exigir, aplicar a alternativa `:-` da decisão 8 do design; verificar que `database.sh postgres` sobe sem as chaves do Mongo preenchidas.
- [x] 1.3 Criar `Projetos/infra/mongo/init/01-logging.js` (coleção, índices, papel `applicationLogWriter` com `insert`/`createIndex`/`listIndexes`/`createCollection`/`collMod` só em `application_logs`, usuários `financeiro_log_writer` e `financeiro_log_reader`, falha explícita com senhas vazias) e aceitar `mongo` em `scripts/dev/database.sh`; verificar com `bash Projetos/scripts/dev/database.sh mongo` em volume novo: container saudável, porta só em `127.0.0.1`, `getIndexes()` com TTL e os três índices.
- [x] 1.4 Verificar privilégios via `mongosh`: `writer` insere em `application_logs`, mas `find`, `deleteMany` e acesso a outra coleção são negados; `reader` lê e não insere; Postgres continua operando com o Mongo ligado e após `docker stop financeiro-mongo-1`.
- [x] 1.5 Documentar no `Projetos/README.md` a subida do Mongo, as variáveis do `.env`, a configuração por User Secrets (`ConnectionStrings:MongoLogging`, `authSource=financeiro_logs`) e o alerta de que o script de init só roda em volume vazio; verificar executando os comandos documentados em sequência.

## 2. Dependência e configuração

- [x] 2.1 Adicionar `MongoDB.Driver` em `Directory.Packages.props` e só em `Financeiro.Infrastructure.csproj`, regenerando os `packages.lock.json` afetados; verificar `dotnet restore Financeiro.slnx --locked-mode`, build Release sem warnings e `Financeiro.Architecture.Tests` verde. Se o pacote não for compatível com `net10.0` sob warnings-as-errors, parar e reavaliar com o usuário.
- [x] 2.2 Criar `MongoLoggingOptions` com validação (`ValidateOnStart`), seção `MongoLogging` desligada em `appsettings.json` e a extensão `AddMongoApplicationLogging` chamada em `Program.cs`; verificar com testes: desligado não registra cliente nem provider; ligado sem `ConnectionStrings:MongoLogging` falha na inicialização com mensagem sem a connection string; limites numéricos inválidos são rejeitados.

## 3. Sanitização e modelo de documento

- [x] 3.1 Extrair a lista-base e o `Redact` recursivo de `AuditWriter` para um `SensitiveDataRedactor` compartilhado em Infrastructure, sem alterar o comportamento da auditoria; verificar que `AuditTests` e `AuditContractsTests` passam sem alteração.
- [x] 3.2 Implementar `LogEntry` e o mapeamento BSON do esquema `schemaVersion = 1` (`timestampUtc`, `level`, `category`, `eventId`, `messageTemplate`, `message`, `properties`, `correlationId`, `traceId`, `request`, `scope`, `exception`, `service`), com a lista de log ampliada (`authorization`, `csrf`, `connectionstring`, `cpf`, `cnpj`) e os limites de truncamento, quantidade e profundidade; verificar com testes unitários de chave sensível aninhada, chave da auditoria também redigida, mensagem truncada com marcador e propriedade acima do limite.
- [x] 3.3 Implementar a política de exceção (tipo sempre, mensagem nunca, `stackTrace` conforme ambiente/`IncludeStackTrace`); verificar com testes para Production, Development e configuração explícita sobrepondo o padrão do ambiente.

## 4. Provider, fila e gravação em lote

- [x] 4.1 Implementar `MongoLoggerProvider` (`ISupportExternalScope`, filtro por `MinimumLevel`, exclusão das próprias categorias e de `MongoDB.*`) e a fila `Channel` limitada com contagem de descartes em `TryWrite`; verificar com testes unitários que o log nunca bloqueia com fila cheia, que descartes são contados e que nenhum evento é gerado pela própria categoria.
- [x] 4.2 Implementar `MongoLogWriter` (`BackgroundService`) sobre a interface de sink, com lote por tamanho e por tempo, `InsertManyAsync` não ordenado e drenagem limitada em `StopAsync`; verificar com sink falso: lote ao atingir `BatchSize`, lote parcial após `FlushIntervalSeconds` e encerramento dentro do timeout com sink travado.
- [x] 4.3 Implementar timeouts e pool do `MongoClientSettings`, retry com backoff, pausa crescente após falhas repetidas, retomada automática e relatório de descartes no console com limite de frequência; verificar com sink falso que alterna falha e sucesso (lote descartado após 3 tentativas, pausa, retomada, uma linha de console por intervalo).
- [x] 4.4 Implementar o inicializador idempotente de coleção e índices (TTL por `RetentionDays`, `collMod` ao divergir, aviso sem permissão, falha que não derruba a API); verificar com teste unitário que exceção no inicializador não impede a aplicação de iniciar.

## 5. Pipeline de requisição

- [x] 5.1 Validar `X-Correlation-Id` em `CorrelationMiddleware` (1–128 caracteres em `[A-Za-z0-9._:-]`, inválido substituído pelo identificador do servidor e nunca logado); verificar em `Api.IntegrationTests` os cenários válido, longo, com quebra de linha e o `ProblemDetails` de erro com o mesmo valor do cabeçalho de resposta, e confirmar que o frontend não envia esse cabeçalho.
- [x] 5.2 Mover o log de conclusão para `finally`, com `durationMs`, caminho sem query string e status final; verificar em `Api.IntegrationTests`, com provider de captura em memória, um único evento por requisição em `GET /health`, em erro 4xx/500 tratado e em caminho com query string.
- [x] 5.3 Criar `RequestLogContext` em `HttpContext.Features`, incluído no escopo do `CorrelationMiddleware` e preenchido por `FinancialContextMiddleware` após `ResolveAsync`; verificar em `Api.IntegrationTests` que o evento de conclusão de requisição anônima não tem IDs, que após login sem espaço só traz `userId` e que com espaço ativo traz `userId`, `tenantId` e `spaceId`.

## 6. Integração com MongoDB real

- [x] 6.1 Criar `tests/Financeiro.Logging.IntegrationTests` (na solução, com lock file, testes com `[Trait("Category","Database")]`, `FINANCEIRO_TEST_MONGO_CONNECTION` obrigatória com falha explícita, database `financeiro_logs_test_<guid>` removido ao final) e `scripts/test/mongo.sh`; verificar que `dotnet test Financeiro.slnx --filter 'Category!=Database'` não os executa e que `mongo.sh` sem a variável falha com mensagem clara.
- [x] 6.2 Testar contra o container local: documento gravado com todos os campos obrigatórios do esquema, índices e TTL criados em duas inicializações seguidas sem duplicar (`listIndexes`) e `collMod` ao mudar `RetentionDays`; verificar com `bash Projetos/scripts/test/mongo.sh`.
- [x] 6.3 Testar a resiliência ponta a ponta: API com destino ligado apontando para porta fechada e depois para o container parado e religado; verificar que status e corpos das requisições não mudam, que descartes são reportados e que a gravação é retomada sem reiniciar a API.

## 7. Verificação integrada

- [x] 7.1 Rodar a paridade de CI do backend (`bash scripts/ci/check.sh backend`, incluindo `dotnet format --verify-no-changes`) e `bash scripts/test/provider.sh` com PostgreSQL; verificar que tudo passa sem exigir MongoDB.
- [x] 7.2 Subir API com `MongoLogging__Enabled=true` e frontend, fazer login, navegar e provocar um erro tratado; verificar via `mongosh` com o usuário `reader` os eventos com `correlationId` igual ao da auditoria da mesma operação, `scope` preenchido e nenhum dado sensível; medir p95 de `/health` e de um endpoint autenticado com destino ligado e desligado e registrar os números no README.
- [x] 7.3 Atualizar `docs/anchors/mongodb-application-logging-anchor.md` marcando o que foi implementado e as decisões tomadas (seção 8); verificar que nenhum segredo foi versionado (`git diff` sem senhas nem connection strings reais).

## Workflow follow-up

- Arquivar a change (`/opsx:archive`) depois da revisão, criando a especificação principal `openspec/specs/application-logging`.
- Planejar em change separada os logs de eventos de negócio (importação, pagamentos) e a consulta de logs, se aprovados.

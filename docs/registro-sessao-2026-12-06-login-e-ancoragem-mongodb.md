# Registro de sessão — 2026-12-06

Teste do fluxo de login e levantamento para logs da aplicação no MongoDB.
Branch: `develop`. Nenhum código da aplicação foi alterado nesta sessão.

> Este registro **não contém senhas nem connection strings**. Credenciais de desenvolvimento ficam em `Projetos/infra/.env` (não versionado) e em `Projetos/src/Financeiro.Api/appsettings.Development.json`.

## 1. Ambiente encontrado

| Item | Estado observado |
|---|---|
| API | já em execução em `https://localhost:7264` (e `http://localhost:5198`), processo `Financeiro.Api` |
| Frontend (Vite) | já em execução em `http://localhost:5173` (proxy de `/api` para a API) |
| PostgreSQL | container `financeiro-postgres-1`, porta `127.0.0.1:55432`, schema já migrado (tabelas `AspNetUsers`, `__EFMigrationsHistory`, etc.) |
| Toolchain | .NET SDK 11.0.100 na máquina (o projeto fixa `10.0.403` em `Projetos/global.json`), Node `v26.13.1` (o `CLAUDE.md` cita `26.10.0`) |

Uma segunda tentativa de subir API e frontend falhou por porta já em uso (7264 e 5173), o que confirmou que as instâncias existentes eram a referência do teste.

## 2. Teste de login

### 2.1 API (curl, com cookie jar e token CSRF)

| Cenário | Resultado |
|---|---|
| `GET /api/v1/auth/me` sem sessão | 401 |
| `POST /auth/login` com credenciais inválidas | 401 |
| `POST /auth/login` sem `X-CSRF-TOKEN` | 400 `Anti-forgery validation failed.` |
| `POST /auth/register` (usuário novo) | 201 |
| `POST /auth/login` válido | 204, cookie de sessão definido |
| `GET /auth/me` logado | 200, `tenantId` e `spaceId` nulos |
| `POST /auth/logout` | 204 |
| `GET /auth/me` após logout | 401 (sessão revogada no servidor) |

### 2.2 Interface (Playwright)

- Tela "Entre na sua conta" carrega com Email, Senha, "Uso autenticação em duas etapas", Entrar e "Criar minha conta".
- Credenciais erradas → alerta: "Email, senha ou código não conferem. Verifique e tente novamente."
- Credenciais corretas → redireciona para `/contas` e exibe o onboarding "Seu primeiro espaço financeiro" (esperado: usuário sem tenant/espaço).
- Console do navegador: apenas 404 de `favicon.ico` e 401 de `/auth/me` antes do login (ambos esperados).

### 2.3 Não coberto

- Login com autenticação em duas etapas (MFA).
- Bloqueio após 5 falhas consecutivas (lockout de 15 minutos).
- Suítes automatizadas (`npm run test:browser`, Vitest, `dotnet test`).

## 3. Efeito colateral no banco de desenvolvimento

Para testar o login foi criado, via `POST /api/v1/auth/register`, o usuário **`teste.login@example.com`** (nome de exibição "Teste Login") no PostgreSQL local. Ele permanece na tabela `AspNetUsers`; o logout só encerra a sessão. O usuário não tem tenant nem espaço.

Se não for mais necessário, deve ser removido (a pedido) após conferir no banco os registros ligados a ele. A senha usada foi definida na chamada de cadastro desta sessão e propositalmente não está registrada aqui.

## 4. Levantamento para logs no MongoDB

Resultado completo em [`docs/anchors/mongodb-application-logging-anchor.md`](anchors/mongodb-application-logging-anchor.md). Resumo:

- **Logging atual:** só `ILogger` padrão (console). Dois pontos de log: `CorrelationMiddleware` (requisição concluída) e `ApiExceptionHandler` (falha). Serviços de negócio não têm log; o Migrator usa `Console`.
- **MongoDB:** inexistente no ambiente (sem container, porta, variável, driver ou menção nos projetos irmãos). O compose só tem perfis `postgres` e `sqlserver`.
- **Restrição de camadas:** Domain e Application não podem ter `PackageReference` (teste `DependencyTests`). O driver e o provider de log ficam em Infrastructure/Api.
- **Auditoria de negócio** (`AuditRecord` / `AuditWriter`) já existe em tabela relacional e fica fora do escopo; liga-se aos logs pelo `CorrelationId`.
- **Proposta:** `ILoggerProvider` próprio com `Channel` limitado e gravação em lote, best-effort, console como destino primário, coleção `application_logs` com TTL.

### Lacunas e inconsistências encontradas

1. O escopo de log não inclui `tenantId`, `spaceId`, `userId`.
2. `X-Correlation-Id` recebido não é validado (tamanho/formato).
3. Não há duração de requisição nos logs.
4. `appsettings.Development.json` está versionado no git com connection strings de desenvolvimento.
5. O `CLAUDE.md` cita `.github/workflows/financeiro-ci.yml`, mas só existe `copilot-setup-steps.yml` em `.github/workflows/`.

### Decisões em aberto

As dúvidas estão na seção 8 do documento de ancoragem (obrigatoriedade do Mongo, retenção/LGPD, stack trace, nível em produção, Serilog vs. provider próprio, consulta de logs, CI, escopo do Migrator/frontend, tratamento do `appsettings.Development.json`).

## 5. Observação de ferramental

Durante a investigação, várias chamadas de shell foram devolvidas pela camada de verificação do modo automático porque um hook reescrevia o comando (por exemplo, trocando `cat`/`grep` por `rtk read`/`rtk grep`) e pedia o reenvio da versão reescrita. Os comandos originais, somente de leitura, foram reexecutados e as leituras de arquivos foram feitas com a ferramenta Read. Se o hook for intencional, vale conferir se ele interfere no modo automático.

## 6. Artefatos produzidos

| Arquivo | Descrição |
|---|---|
| `docs/anchors/mongodb-application-logging-anchor.md` | Documento de ancoragem arquitetural dos logs no MongoDB |
| `docs/registro-sessao-2026-12-06-login-e-ancoragem-mongodb.md` | Este registro |
| `/tmp/claude-1000/s/846437865930/scratchpad/` | Logs temporários (`api.log`, `fe.log`) e cookie jar do teste; descartáveis |

Estado do git ao final: `CLAUDE.md` modificado e arquivos não rastreados (`.playwright-mcp/`, `prompts/2026-12-06/`, esta pasta de docs). Nada foi commitado.

## 7. Próximos passos sugeridos

1. Decidir se o usuário `teste.login@example.com` deve ser removido.
2. Responder as dúvidas em aberto e registrar a decisão (change OpenSpec).
3. Mover as credenciais de `appsettings.Development.json` para User Secrets.
4. Se quiser cobertura maior de login: testar MFA e lockout, e rodar `npm run test:browser`.
5. Adicionar `.playwright-mcp/` ao `.gitignore` (gerado pelo teste no navegador).

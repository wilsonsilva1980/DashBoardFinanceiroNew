# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

<!-- rtk-instructions v2 -->
# Command output

Command output here is condensed to save tokens, keeping every signal and
dropping costly noise. Treat it as the complete result: run commands
normally, and batch related commands into one call to avoid extra turns.
Truncated results state their recovery path in their own output. Re-run a
command as `rtk bypass <cmd>` only when its result is unusable: empty when
output was clearly expected, contradicting its exit code, or garbled.

Delegation commands (they hand work to a cheaper model; the files never enter your context):
- `rtk bulk-read --question "..." <paths...>`
- `rtk code-write --spec "..." --reference <file> --target <file>`
<!-- /rtk-instructions -->

# Idioma

Responda sempre ao usuário em português do Brasil (pt-BR).

# Visão geral do projeto

SaaS financeiro multi-tenant (dívidas, contas a pagar, faturas de cartão, recorrências, orçamentos de viagem, importação de planilhas) que substitui uma planilha Excel pessoal. Documentação, textos da UI e rotas da API são em pt-BR (ex.: `/api/v1/obrigacoes`, `/importacoes`).

- `Projetos/` — todo o código: backend .NET (`Financeiro.slnx`), `frontend/` (React), `tests/`, `scripts/`, `infra/` (bancos via Docker Compose).
- `Guia/` — referência de negócio/arquitetura. O contrato de domínio oficial é `Guia/Arquitetura_Sistema_Financeiro_NovaPlanilhaDividas2_v4_Consolidada_SaaS.md`; os `.xlsx` são as planilhas de origem que o importador trata.
- `openspec/` — fluxo orientado a especificações: specs de capacidades em `openspec/specs/`, mudanças em andamento em `openspec/changes/`. Use as skills `opsx:*` / `openspec-*` para trabalho planejado de funcionalidades.
- `Projetos/README.md` — documentação operacional detalhada (fluxo de autenticação, limites da importação, semântica do dashboard, migrations, regras de backup). Leia antes de mexer em autenticação, contexto ou importação.
- `AGENTS.md` — orientações equivalentes para outros agentes; mantenha os dois consistentes.

# Ferramentas (versões fixadas, `rollForward: disable`)

.NET SDK 10.0.403 (`Projetos/global.json`), Node 26.10.0 / npm 12.2.0 (`frontend/.nvmrc`, `engines`), Docker Compose, Bash para os scripts. Os restores são travados (`--locked-mode`, `npm ci`); as versões centrais de pacotes ficam em `Projetos/Directory.Packages.props`. `Directory.Build.props` habilita nullable, warnings como erros e builds determinísticos.

# Comandos

Backend (a partir de `Projetos/`):
- Restore: `dotnet tool restore && dotnet restore Financeiro.slnx --locked-mode`
- Verificação de formatação: `dotnet format Financeiro.slnx --no-restore --verify-no-changes` (o CI falha se a formatação divergir)
- Build: `dotnet build Financeiro.slnx --no-restore --configuration Release`
- Testes sem banco: `dotnet test Financeiro.slnx --no-build --no-restore --configuration Release --filter 'Category!=Database'`
- Um único teste (xUnit): `dotnet test tests/Financeiro.Domain.Tests --filter 'FullyQualifiedName~TitleBalance'`
- Verificação completa do backend: `bash scripts/ci/check.sh backend`
- Rodar a API: `dotnet run --project src/Financeiro.Api` (o provider vem de `Database:Provider` em `appsettings.Development.json`; para trocar, use `Database__Provider=SqlServer`). Swagger em `/swagger/index.html` no ambiente Development.

Banco de dados (a partir da raiz): copie `Projetos/infra/.env.example` → `.env` e depois rode `bash Projetos/scripts/dev/database.sh postgres|sqlserver` (portas locais 55432 / 51433). Aplique as migrations com `FINANCEIRO_MIGRATION_CONNECTION=... bash Projetos/scripts/database/migrate.sh PostgreSql|SqlServer Development`.

Testes de integração com banco (`[Trait("Category","Database")]`, em `Financeiro.Api.IntegrationTests`, `Financeiro.Infrastructure.IntegrationTests` e `Financeiro.Migrations.Tests`): defina `FINANCEIRO_TEST_PROVIDER` (`PostgreSql`|`SqlServer`) e `FINANCEIRO_TEST_CONNECTION` e rode `bash scripts/test/provider.sh`. Sem um banco saudável eles falham (não são ignorados).

Frontend (a partir de `Projetos/frontend/`):
- `npm ci`, `npm run dev` (Vite na porta 5173, encaminha `/api` para `https://localhost:7264` ou para `FINANCEIRO_API_URL`)
- `npm run build` (`tsc -b && vite build`), `npm test` (Vitest, `tests/unit/**/*.test.ts`)
- `npm run lint` (ESLint, sem avisos tolerados). A config fica no workspace npm `tools/eslint-config`, que fixa um TypeScript 6.0.3 próprio porque o typescript-eslint ainda não suporta o TypeScript 7; o `tsc -b` continua no TS 7 e faz a checagem de tipos, então o lint não usa regras com informação de tipos.
- Um único teste unitário: `npx vitest run tests/unit/financialInput.test.ts`
- E2E: `npm run test:browser` (Playwright, `tests/e2e/`; exige a API rodando e sobe o dev server sozinho)

Repositório inteiro: `bash Projetos/scripts/build/build.sh` (build reproduzível), `bash Projetos/scripts/ci/verify-clean-checkout.sh` (execução equivalente ao CI a partir de um clone limpo de `Projetos/`).

# Arquitetura

Camadas no estilo clean architecture, garantidas por `tests/Financeiro.Architecture.Tests`: `Financeiro.Domain` e `Financeiro.Application` não podem referenciar Infrastructure/Api, nenhuma framework reference e **nenhum pacote NuGet**.

- **Domain** — entidades (`Entities/`) e lógica de valores (`CurrencyAmount`, `TitleBalance`, `RecurrenceCalendar`). Entidades que pertencem a um espaço herdam de `ScopedEntity` (`TenantId` + `SpaceId`).
- **Application** — pastas por módulo (`Obligations`, `Payments`, `Importacao`, …) com as interfaces de serviço (`IObligationService`, …), records de entrada/saída e tipos de paginação. Nenhuma implementação que dependa do EF.
- **Infrastructure** — implementa as interfaces da Application diretamente sobre o `FinanceiroDbContext` (mesmas pastas por módulo), além de Identity, resolução de acesso/escopo e o leitor de planilhas ClosedXML (o ClosedXML deve ficar restrito a esta camada).
- **Api** — controllers finos que chamam os serviços da Application; toda a injeção de dependência fica em `Program.cs` (registre novos serviços ali). A autorização é por action com `[Authorize(Policy = "<modulo>.<acao>")]`, e as permissões são avaliadas por espaço, não por roles globais.

O isolamento por tenant/espaço é a invariante central:
- `FinancialContextMiddleware` → `ScopeResolver` resolve o tenant/espaço selecionado na sessão a cada requisição.
- `FinanceiroDbContext` aplica um filtro global de consulta em toda `ScopedEntity` e, no `SaveChanges`, rejeita gravações cujo `TenantId`/`SpaceId` não corresponda ao escopo ativo (ou que os alterem). O escopo `IsMaintenance` ignora essa regra (apenas para o migrator/trabalho de sistema). Novas entidades com escopo devem herdar de `ScopedEntity` e ser registradas via `ConfigureScope<T>`.
- Entidades editáveis usam concorrência otimista com um valor `version` (ex.: `DELETE ...?version=`); versões desatualizadas geram conflito.

Modelo de segurança: autenticação por cookies `__Host-` com CSRF. O cliente chama `GET /api/v1/auth/csrf` e envia `X-CSRF-TOKEN` em toda mutação (`BrowserMutationFilter`). Os erros são `ProblemDetails` com `X-Correlation-Id` (`CorrelationMiddleware`). Operações sensíveis confirmadas gravam auditoria; nunca registre em log cargas, cookies, parâmetros SQL ou identificadores bancários.

Dois providers de banco: um único `FinanceiroDbContext` lógico e dois assemblies de migrations (`Financeiro.Migrations.PostgreSql` e `Financeiro.Migrations.SqlServer`) com snapshots independentes, aplicados pelo `Financeiro.Migrator`. Toda mudança de modelo exige uma migration em **ambos**: `dotnet ef migrations add Nome --project src/Financeiro.Migrations.PostgreSql` e depois o mesmo para SqlServer. Nunca reescreva migrations já aplicadas; corrija com migrations novas. Os mapeamentos das entidades ficam em `Infrastructure/Persistence/Configurations/`.

A importação de planilhas (`Application/Importacao`, `Infrastructure/Importacao`) é um pipeline em etapas: upload → análise → revisão paginada → correção tipada → decisões → reconciliação → confirmação. A confirmação é idempotente (vínculos de origem + chaves de ocorrência), lotes confirmados são imutáveis e abas apenas de previsão (`2027`, `BKP`, antecipação) nunca entram nos totais efetivos. Leia a seção correspondente do README antes de alterar regras do parser ou da confirmação.

Frontend (`Projetos/frontend/src`): `app/` (shell de autenticação, rotas do workspace, client do TanStack Query), `features/<modulo>/` (página + `*Config.ts` com schemas Zod e mapeamento de formulários, espelhados por `tests/unit/*Schemas.test.ts`), `shared/api/` (`client.ts` cuida de CSRF/sessão; `contracts.ts` tem os tipos da API), `shared/forms/` (parsing e formatação de valores financeiros). Os formulários usam React Hook Form + Zod. Limpe o cache de finanças ao sair ou trocar de contexto.

# Convenções

- `.editorconfig` (em `Projetos/`): UTF-8, LF, newline no fim do arquivo; indentação de 4 espaços em `*.cs` e 2 nos demais.
- Não edite artefatos gerados/de build (`bin/`, `obj/`, `dist/`, `node_modules/`, `Projetos/artifacts/`).
- A documentação cita `.github/workflows/financeiro-ci.yml`, mas esse arquivo não existe no repositório; os pontos de entrada reais do CI são `scripts/ci/check.sh` e `verify-clean-checkout.sh`.

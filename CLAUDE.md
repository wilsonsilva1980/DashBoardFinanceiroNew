# CLAUDE.md

Este arquivo orienta o Claude Code (claude.ai/code) ao trabalhar neste repositório.

## Idioma

Responda sempre em português do Brasil (pt-BR): conversas, explicações, mensagens de commit, descrições de PR e documentação. Mantenha em inglês apenas identificadores de código, nomes de comandos e termos técnicos consagrados.

## Visão geral

SaaS multi-tenant de finanças pessoais/empresariais (dívidas, obrigações, pagamentos, faturas de cartão de crédito, recorrências, orçamentos de viagem, dashboard e importação de planilhas). Documentação e interface estão em pt-BR. Todo o código da aplicação fica em `Projetos/`; `Guia/` reúne os contratos de negócio e arquitetura (comece por `Guia/Arquitetura_Sistema_Financeiro_NovaPlanilhaDividas2_v4_Consolidada_SaaS.md`); `openspec/` guarda os artefatos de mudança orientada por especificação (`openspec/specs/*` são as especificações principais de capacidades e `openspec/changes/*` são as mudanças em andamento; use as skills `opsx:*` / `openspec-*`). `AGENTS.md` e `Projetos/README.md` trazem mais detalhes (fluxo de autenticação, limites de importação, regras de backup/rollback).

Toolchain fixada (sem roll-forward): .NET SDK `10.0.403` (`Projetos/global.json`), Node `26.10.0`, npm `12.2.0`, Docker Compose para os bancos locais, Bash para scripts.

## Comandos

Backend (executar a partir de `Projetos/`):
- Restore: `dotnet tool restore && dotnet restore Financeiro.slnx --locked-mode` (os lock files são obrigatórios; `Directory.Build.props` também ativa warnings-as-errors, Nullable e Deterministic)
- Verificação de formatação: `dotnet format Financeiro.slnx --no-restore --verify-no-changes`
- Build: `dotnet build Financeiro.slnx --no-restore --configuration Release`
- Testes sem banco: `dotnet test Financeiro.slnx --no-build --no-restore --configuration Release --filter 'Category!=Database'`
- Teste único: adicione `--filter 'FullyQualifiedName~SomeTestClass.SomeMethod'` (ou aponte para um projeto em `tests/`)
- Testes com banco (marcados com `[Trait("Category","Database")]`, exigem um provider em execução): defina `FINANCEIRO_TEST_PROVIDER` (`PostgreSql`|`SqlServer`) e `FINANCEIRO_TEST_CONNECTION`, depois execute `bash scripts/test/provider.sh`. Eles falham explicitamente (não são ignorados) se a configuração estiver ausente.
- Executar a API: `dotnet run --project src/Financeiro.Api --launch-profile https` (os cookies `__Host-` exigem HTTPS; troque o provider com `Database__Provider=SqlServer`)
- Banco local: a partir da raiz do repositório, `bash Projetos/scripts/dev/database.sh postgres|sqlserver` (precisa de `Projetos/infra/.env` criado a partir de `.env.example`; portas 55432 / 51433; um provider por vez, nunca apague volumes para trocar)

Frontend (executar a partir de `Projetos/frontend/`): `npm ci`, `npm run dev` (faz proxy de `/api` para a API local), `npm run build` (`tsc -b && vite build`), `npm test` (Vitest; arquivo único: `npx vitest run caminho/do/arquivo.test.ts`), `npm run test:browser` (Playwright).

Paridade com a CI: `bash scripts/ci/check.sh backend|frontend` (a partir de `Projetos/`); verificação completa de checkout limpo: `bash Projetos/scripts/ci/verify-clean-checkout.sh`; build reproduzível: `bash Projetos/scripts/build/build.sh`. Workflow: `.github/workflows/financeiro-ci.yml`.

## Arquitetura

O backend (`Projetos/src`) é em camadas: `Financeiro.Domain` (entidades) → `Financeiro.Application` (pastas por funcionalidade: Access, Accounts, Catalogs, Dashboard, Importacao, Obligations, Payments, Recurrences, Travel) → `Financeiro.Infrastructure` (persistência EF Core, Identity, parser ClosedXML) → `Financeiro.Api` (controllers enxutos, `Security/`). As camadas são verificadas por `tests/Financeiro.Architecture.Tests`; o ClosedXML fica restrito à Infrastructure.

Provider de banco duplo: um único contexto EF lógico, mas **dois assemblies de migrations com snapshots independentes** (`Financeiro.Migrations.PostgreSql`, `Financeiro.Migrations.SqlServer`), aplicados pelo `Financeiro.Migrator`. Uma mudança no modelo exige uma migration em *cada* assembly (`dotnet ef migrations add Nome --project src/Financeiro.Migrations.<Provider>` a partir de `Projetos/`); migrations já aplicadas são corrigidas para frente, nunca reescritas. A conexão de migração vem de `FINANCEIRO_MIGRATION_CONNECTION` via `bash scripts/database/migrate.sh <PostgreSql|SqlServer> <Ambiente>`. Cada implantação usa exatamente um provider. Precedência de conexão: `ConnectionStrings:Financeiro` substitui `ConnectionStrings:<Provider>`.

Tenancy e segurança: toda requisição opera em um tenant + espaço selecionados; as permissões são por espaço (Administrador, Gestor financeiro, Operador, Leitor). A autenticação é por cookie (`__Host-`, HttpOnly, SameSite=Strict) com sessões revogáveis no servidor; toda mutação exige um `X-CSRF-TOKEN` obtido em `GET /api/v1/auth/csrf`. Operações sensíveis gravam registros de auditoria vinculados a `X-Correlation-Id`; nunca registre em log payloads, parâmetros SQL, cookies ou identificadores bancários literais.

Regras de domínio importantes: a importação de planilhas é um fluxo em etapas (upload → análise → revisão paginada → decisões → reconciliação → confirmação); o `.xlsx` original é descartado e lotes confirmados são imutáveis; abas de previsão/cenário (`2027`, `BKP`, antecipação) nunca entram nos totais efetivos; posições de conta são observações, não movimentações; fatos históricos desconhecidos permanecem desconhecidos.

Frontend (`Projetos/frontend/src`): React 19 + Vite + TypeScript, react-router, TanStack Query, React Hook Form + Zod. As páginas ficam em `features/<área>/` com um `*Config.ts` por funcionalidade; código compartilhado em `shared/{api,forms,ui}`; shell da aplicação, autenticação e workspace em `app/`. Limpe o cache de queries financeiras no logout e na troca de contexto.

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

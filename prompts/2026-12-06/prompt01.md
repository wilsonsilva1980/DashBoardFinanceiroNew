Atue como Arquiteto de Software e Desenvolvedor Sênior.

Sua tarefa é analisar o ambiente e os projetos relevantes deste workspace para produzir um **documento de ancoragem arquitetural e técnica** focado na implementação de **logs da aplicação no MongoDB**, e salvá-lo em:
`/home/wilsons/Documentos/ProjetosEstudos/CodexIA004/DashBoardFinanceiroNew/docs/anchors/`

### Regras de execução e investigação
1. **Não invente caminhos, pacotes, classes, portas, variáveis de ambiente ou padrões.** Tudo o que for afirmado sobre o código, infraestrutura ou banco de dados deve ser verificado no ambiente local (arquivos do projeto, soluções, `docker-compose`, `.env`, configurações, pacotes instalados e projetos irmãos/relacionados se existirem no ambiente).
2. **Crie o diretório de destino caso não exista** e escolha um nome de arquivo claro, descritivo e padronizado em kebab-case ou snake_case (ex.: `mongodb-application-logging-anchor.md`).
3. **Separe claramente fatos observados no código/ambiente vs. decisões arquiteturais propostas** para a integração com o MongoDB.

### O que você deve investigar antes de redigir o documento
1. **Projeto alvo e estrutura:**
   - Inspecione `/home/wilsons/Documentos/ProjetosEstudos/CodexIA004/DashBoardFinanceiroNew` (e verifique se há outros projetos relacionados no ambiente, como em `/home/wilsons/Documentos/ProjetosEstudos/` ou `CodexIA*`, apenas quando ajudarem a entender padrões, convenções ou infraestrutura compartilhada).
   - Identifique a stack exata (linguagens, frameworks, versões de SDK/runtime, camadas/projetos da solução, padrões de arquitetura, injeção de dependência, middlewares, filtros/interceptors, tratamento de exceções e configuração).
2. **Estado atual de logging e observabilidade:**
   - Localize como os logs são feitos hoje (ex.: `ILogger`, Serilog, NLog, console, arquivos, interceptors/middlewares, logging estruturado, correlation/request ID, mascaramento de dados sensíveis/PII).
   - Identifique pontos críticos de falha, requisições HTTP, importações/processamentos em lote, integrações externas e exceções não tratadas.
3. **Infraestrutura e MongoDB:**
   - Verifique se já existe MongoDB configurado ou rodando (localmente, via Docker/Compose, connection strings, variáveis de ambiente, credenciais ou bibliotecas/drivers já referenciados).
   - Caso ainda não exista configuração de MongoDB, defina os requisitos mínimos de conexão, resiliência, timeout, índices/TTL (se aplicável ao propósito do log) e segregação de ambientes.

### Estrutura obrigatória do documento de ancoragem a ser salvo
O documento salvo em `/home/wilsons/Documentos/ProjetosEstudos/CodexIA004/DashBoardFinanceiroNew/docs/anchors/` deve conter, no mínimo, as seguintes seções:

1. **Contexto e Escopo Verificado:** Resumo do projeto, estrutura de pastas/camadas, stack real encontrada e escopo da implementação de logs no MongoDB.
2. **Diagnóstico do Estado Atual:** Como o logging funciona hoje, o que já existe, lacunas identificadas (ex.: falta de contexto estruturado, correlation ID, risco de logar dados sensíveis, ausência de sink/repositório para MongoDB) e dependências do ambiente.
3. **Decisões de Arquitetura e Design de Logs:**
   - Modelo de documento/schema do log no MongoDB (campos obrigatórios, metadados, contexto de execução, nível, erro/stack trace, timestamps).
   - Estratégia de integração com a stack existente (ex.: sink de biblioteca de logging, abstração própria, fila/buffer ou escrita assíncrona/não bloqueante para não degradar latência).
   - Política de resiliência e fallback (o que acontece se o MongoDB estiver indisponível ou lento — nunca derrubar o fluxo principal por falha de log).
   - Governança, segurança e retenção (sanitização de dados sensíveis, níveis por ambiente, índices e TTL/tamanho de coleção).
4. **Pontos de Ancoragem no Código (Code Anchors):** Arquivos, camadas, classes, middlewares, serviços ou pontos de entrada reais encontrados no repositório onde a solução deve se conectar, com justificativa técnica.
5. **Configuração e Variáveis de Ambiente:** Chaves necessárias, exemplos seguros (sem segredos reais) e onde devem ser carregadas/validadas.
6. **Plano de Implementação Incremental e Critérios de Aceite:** Etapas ordenadas e testáveis (unitários, integração, comportamento em falha do MongoDB e validação de payload/latência).
7. **Riscos, Trade-offs e Dúvidas em Aberto:** Pontos que exigem confirmação antes ou durante a implementação.

Ao final da execução no terminal, apresente um resumo objetivo contendo: o caminho completo do arquivo criado, os principais achados do repositório e os próximos passos recomendados.
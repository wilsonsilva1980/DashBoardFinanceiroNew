# application-logging Specification

## Purpose

Fornecer registro técnico e operacional da aplicação, correlacionável com a auditoria de negócio, com conteúdo seguro e envio opcional e resiliente para um armazenamento durável de logs, sem afetar as operações financeiras.

## Requirements

### Requirement: Request correlation identifier is validated
O sistema SHALL aceitar o `X-Correlation-Id` recebido somente quando ele tiver no máximo 128 caracteres, todos letras ASCII, dígitos, `-`, `_`, `.` ou `:`. Em caso contrário, ou na ausência do cabeçalho, o sistema SHALL usar um identificador gerado pelo servidor, o mesmo valor devolvido no cabeçalho de resposta, em `ProblemDetails`, nos logs e na auditoria daquela requisição.

#### Scenario: Cabeçalho válido é preservado
- **WHEN** uma requisição chega com `X-Correlation-Id: pedido-2026_12.07:a1`
- **THEN** a resposta devolve o mesmo valor em `X-Correlation-Id` e os logs e registros de auditoria da requisição usam esse valor

#### Scenario: Cabeçalho longo ou com caracteres inválidos é substituído
- **WHEN** uma requisição chega com `X-Correlation-Id` de 300 caracteres ou contendo quebra de linha, espaço ou `<`
- **THEN** a resposta devolve um identificador gerado pelo servidor, diferente do recebido, e o valor recebido não aparece em nenhum log

#### Scenario: Erro devolve o identificador efetivo
- **WHEN** uma requisição com cabeçalho inválido termina em erro tratado
- **THEN** `correlationId` e `traceId` em `ProblemDetails` são iguais ao identificador devolvido no cabeçalho de resposta

### Requirement: Every request emits a completion log entry
O sistema SHALL emitir exatamente um evento de conclusão por requisição HTTP, inclusive quando ela termina em erro, contendo método, caminho sem query string, status final e duração em milissegundos.

#### Scenario: Requisição bem-sucedida
- **WHEN** um cliente faz `GET /health`
- **THEN** é emitido um evento de conclusão com método `GET`, caminho `/health`, status 200 e duração não negativa

#### Scenario: Requisição com exceção
- **WHEN** uma requisição falha com exceção convertida em resposta 500 ou 4xx pelo tratador de erros
- **THEN** é emitido um evento de conclusão com o status final devolvido ao cliente e a duração da requisição

#### Scenario: Query string não é registrada
- **WHEN** uma requisição é feita para um caminho com query string contendo valores
- **THEN** o evento registra apenas o caminho, sem a query string

### Requirement: Authenticated context enriches log entries
O sistema SHALL incluir nos eventos de log o identificador do usuário, do tenant e do espaço ativos quando o contexto autenticado da requisição tiver sido resolvido pelo servidor, usando apenas identificadores opacos, nunca e-mail, nome ou dados financeiros.

#### Scenario: Requisição autenticada com espaço selecionado
- **WHEN** um usuário autenticado com tenant e espaço ativos faz uma requisição
- **THEN** o evento de conclusão contém os identificadores de usuário, tenant e espaço resolvidos pelo servidor

#### Scenario: Requisição anônima
- **WHEN** uma requisição sem sessão é concluída
- **THEN** o evento de conclusão não contém identificadores de usuário, tenant ou espaço

### Requirement: Log entries never contain sensitive data
O sistema SHALL redigir, antes de qualquer gravação durável, valores de propriedades cujo nome indique credencial, token, cookie, segredo, CSRF, autorização, connection string ou identificador bancário, em qualquer nível de aninhamento, e SHALL limitar tamanho de mensagens e propriedades. Corpos de requisição/resposta, cookies, parâmetros SQL e conteúdo de planilhas MUST NOT ser gravados.

#### Scenario: Propriedade sensível aninhada
- **WHEN** um evento contém uma propriedade estruturada com a chave `password` ou `accountNumber` dentro de um objeto aninhado
- **THEN** o documento gravado contém `[REDACTED]` no lugar do valor

#### Scenario: Mensagem muito longa
- **WHEN** um evento tem mensagem renderizada maior que o limite configurado
- **THEN** o documento gravado contém a mensagem truncada no limite e indicação de truncamento

#### Scenario: Mesma regra da auditoria
- **WHEN** uma chave é considerada sensível pela auditoria de negócio
- **THEN** a mesma chave também é redigida nos logs técnicos

### Requirement: Exception details follow an environment policy
O sistema SHALL gravar sempre o tipo da exceção associada a um evento, MUST NOT gravar a mensagem da exceção e SHALL gravar o *stack trace* somente nos ambientes Development e Staging ou quando a inclusão estiver habilitada explicitamente por configuração.

#### Scenario: Erro em produção
- **WHEN** uma exceção é registrada no ambiente Production sem habilitação explícita de *stack trace*
- **THEN** o documento gravado contém o tipo da exceção e não contém mensagem nem *stack trace*

#### Scenario: Erro em desenvolvimento
- **WHEN** uma exceção é registrada no ambiente Development
- **THEN** o documento gravado contém o tipo e o *stack trace*, e não contém a mensagem da exceção

### Requirement: Durable log destination is optional and validated at startup
O sistema SHALL manter o envio de logs para o MongoDB desligado por padrão. Quando desligado, MUST NOT abrir conexão com o MongoDB. Quando ligado sem connection string ou com configuração inválida, SHALL falhar na inicialização com mensagem clara que não revele segredos. O console SHALL continuar recebendo os logs em qualquer caso.

#### Scenario: Destino desligado
- **WHEN** a aplicação inicia sem habilitar o destino MongoDB
- **THEN** nenhuma conexão com MongoDB é tentada e os logs continuam no console

#### Scenario: Destino ligado sem connection string
- **WHEN** a aplicação inicia com o destino MongoDB habilitado e sem connection string
- **THEN** a inicialização falha com mensagem que identifica a configuração ausente, sem exibir credenciais

#### Scenario: Destino ligado e configurado
- **WHEN** a aplicação inicia com o destino habilitado e um MongoDB acessível
- **THEN** os eventos de log passam a ser gravados na coleção `application_logs` e continuam no console

### Requirement: Durable log destination never affects requests
O sistema SHALL enviar eventos ao MongoDB de forma assíncrona, sem I/O na thread da requisição. Indisponibilidade, lentidão ou erro do MongoDB MUST NOT alterar status, corpo, atomicidade nem falhar requisições, transações financeiras ou a inicialização com o destino já validado; eventos não gravados SHALL ser descartados e contabilizados.

#### Scenario: MongoDB indisponível
- **WHEN** o destino está habilitado e o MongoDB fica inacessível durante o funcionamento da API
- **THEN** as requisições continuam devolvendo os mesmos status e corpos, e os eventos não gravados são contabilizados como descartados

#### Scenario: Fila cheia
- **WHEN** a produção de eventos excede a capacidade da fila configurada
- **THEN** os eventos excedentes são descartados sem bloquear a requisição e o total descartado é reportado periodicamente no console

#### Scenario: Recuperação do MongoDB
- **WHEN** o MongoDB volta a ficar acessível após falhas repetidas
- **THEN** a gravação de novos eventos é retomada sem reiniciar a aplicação

#### Scenario: Encerramento da aplicação
- **WHEN** a aplicação é encerrada normalmente com eventos ainda na fila
- **THEN** o sistema tenta gravá-los dentro de um tempo limite curto e conclui o encerramento mesmo que o MongoDB não responda

### Requirement: Stored log documents follow a versioned schema
O sistema SHALL gravar cada evento como um documento com instante UTC do evento, nível, categoria, template da mensagem, mensagem sanitizada, identificador de correlação quando houver requisição, identificação do serviço (nome, versão, ambiente, provider relacional, instância) e versão do esquema do documento.

#### Scenario: Evento de requisição gravado
- **WHEN** uma requisição concluída gera um evento com o destino habilitado
- **THEN** o documento contém `timestampUtc`, `level`, `category`, `messageTemplate`, `message`, `correlationId`, `request` com método, caminho, status e duração, `service` e `schemaVersion`

### Requirement: Log storage enforces retention and query indexes
O sistema SHALL garantir, de forma idempotente na inicialização com destino habilitado, a coleção `application_logs` com expiração automática pelo instante do evento após o número de dias configurado e índices por correlação, por nível e instante e por tenant e instante. Falha nessa preparação MUST NOT impedir o funcionamento da API.

#### Scenario: Inicialização repetida
- **WHEN** a aplicação inicia mais de uma vez contra o mesmo database de logs
- **THEN** a coleção possui exatamente um índice de expiração e um índice de cada tipo, sem erro

#### Scenario: Documento expirado
- **WHEN** um documento ultrapassa o período de retenção configurado
- **THEN** ele é removido automaticamente pelo MongoDB

### Requirement: Local MongoDB is provided through Docker with least privilege
O ambiente de desenvolvimento SHALL oferecer o MongoDB como serviço Docker opcional, com imagem fixada por digest, porta publicada apenas em `127.0.0.1`, autenticação obrigatória, dados em volume persistente e senhas fora do controle de versão. A aplicação SHALL usar um usuário restrito à coleção de logs, sem permissão de leitura ou remoção, e a consulta SHALL usar um usuário somente leitura.

#### Scenario: Subida do serviço local
- **WHEN** o desenvolvedor executa o script de banco local com o valor `mongo`
- **THEN** o container fica saudável, acessível apenas por `127.0.0.1` e com autenticação exigida

#### Scenario: Privilégio do usuário de escrita
- **WHEN** a aplicação, autenticada com o usuário de escrita, tenta ler ou remover documentos de `application_logs` ou acessar outra coleção
- **THEN** o MongoDB nega a operação, enquanto inserções em `application_logs` são aceitas

#### Scenario: Convivência com o banco relacional
- **WHEN** o MongoDB local é iniciado ou parado
- **THEN** o PostgreSQL ou SQL Server locais continuam operando e nenhum volume existente é apagado

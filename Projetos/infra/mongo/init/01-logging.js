// Inicialização do MongoDB local de logs da aplicação.
// Executado pelo entrypoint da imagem oficial (mongosh, usuário root) somente
// na primeira subida de um volume vazio. Não contém segredos: as senhas vêm do
// ambiente do container, definido a partir de Projetos/infra/.env.

function requiredEnv(name) {
  const value = process.env[name];
  if (!value || value.trim() === "") {
    throw new Error(`${name} must be set in Projetos/infra/.env before starting the mongo profile.`);
  }
  return value;
}

const writerPassword = requiredEnv("MONGO_LOG_WRITER_PASSWORD");
const readerPassword = requiredEnv("MONGO_LOG_READER_PASSWORD");
const retentionDays = parseInt(process.env.MONGO_LOG_RETENTION_DAYS || "30", 10);
if (!Number.isInteger(retentionDays) || retentionDays < 1) {
  throw new Error("MONGO_LOG_RETENTION_DAYS must be a positive integer.");
}

const logs = db.getSiblingDB("financeiro_logs");
logs.createCollection("application_logs");

logs.createRole({
  role: "applicationLogWriter",
  privileges: [{
    resource: { db: "financeiro_logs", collection: "application_logs" },
    actions: ["insert", "createIndex", "listIndexes", "createCollection", "collMod"]
  }],
  roles: []
});

logs.createUser({ user: "financeiro_log_writer", pwd: writerPassword, roles: ["applicationLogWriter"] });
logs.createUser({ user: "financeiro_log_reader", pwd: readerPassword, roles: [{ role: "read", db: "financeiro_logs" }] });

const collection = logs.getCollection("application_logs");
collection.createIndex({ timestampUtc: 1 }, { name: "ttl_timestampUtc", expireAfterSeconds: retentionDays * 86400 });
collection.createIndex({ correlationId: 1 }, { name: "ix_correlationId" });
collection.createIndex({ level: 1, timestampUtc: -1 }, { name: "ix_level_timestamp" });
collection.createIndex({ "scope.tenantId": 1, timestampUtc: -1 }, { name: "ix_tenant_timestamp" });

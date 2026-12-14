# BillingEngine

Motor de cobranca recorrente — prova de conceito de portfolio.

## Visao Geral

Dois processos: **BillingEngine.API** (Web API) e **BillingEngine.Worker** (Background Service).

Tres fluxos ponta a ponta:
1. **Auth** — Register, Login, MFA Verify, Refresh
2. **Subscriptions** — CreateSubscription, GetSubscription
3. **Billing** — TriggerBilling, GetBillingAttempts

## Arquitetura

```
BillingEngine.Domain           (entidades, value objects, enums, interfaces)
BillingEngine.Application      (CQRS com MediatR, validacao com FluentValidation)
BillingEngine.Infrastructure   (EF Core + PostgreSQL, Redis, RabbitMQ, JWT, Argon2, AES-256-GCM)
BillingEngine.API              (Minimal APIs, Swagger, JWT Bearer)
BillingEngine.Worker           (MassTransit consumer, BackgroundService)
```

## Como rodar

Pre-requisitos: Docker Desktop (ou outro daemon Docker) rodando.

`.env` nunca e commitado (esta no `.gitignore`) — ele e local de cada
desenvolvedor e e sempre criado a partir do `.env.example`, que so tem
placeholders, nunca segredos reais.

**Opcao recomendada (Windows/PowerShell)** — gera `.env` com `DB_PASSWORD`,
`RABBITMQ_PASS` e `AES_KEY` aleatorios e validos automaticamente (nunca
sobrescreve um `.env` existente):

```powershell
./scripts/setup-env.ps1
```

**Opcao manual** (qualquer SO):

```bash
cp .env.example .env
```

Depois edite o `.env` gerado e troque `AES_KEY` por uma chave real — o
placeholder do `.env.example` **nao** e uma chave valida e a API/Worker vao
falhar ao subir (`Encryption:Key deve conter exatamente 32 bytes`) se ele nao
for substituido:

```bash
openssl rand -base64 32
```

`DB_PASSWORD`, `RABBITMQ_USER`/`RABBITMQ_PASS` e `CERT_PASSWORD` ja tem valores de
desenvolvimento funcionais no `.env.example` (`CERT_PASSWORD` vazio e esperado —
sem certificado configurado, a API gera uma chave RSA efemera automaticamente).

```bash
docker-compose up --build
```

A API estara disponivel em `http://localhost:8080/swagger`. Isso sobe `api`,
`worker`, `postgres`, `redis` e `rabbitmq` como containers **persistentes**
(ficam visiveis no Docker Desktop ate serem parados). Isso e diferente dos
testes de integracao (`dotnet test .../BillingEngine.IntegrationTests...`), que
usam Testcontainers para subir containers proprios e efemeros — eles aparecem
no Docker Desktop só durante a execucao da suite e sao destruidos (removidos)
automaticamente assim que os testes terminam, por isso não ficam visíveis depois.

## Testes

```bash
# Unitarios (mocks + SQLite in-memory, nao precisa de Docker) — rapidos, rodam sempre
dotnet test tests/BillingEngine.UnitTests/BillingEngine.UnitTests.csproj

# Integracao (Testcontainers: PostgreSQL, Redis, RabbitMQ reais) — precisa do Docker rodando
dotnet test tests/BillingEngine.IntegrationTests/BillingEngine.IntegrationTests.csproj
```

Os testes de integracao sobem containers efemeros automaticamente (nenhuma credencial real ou
servico pago envolvido) e os destroem ao final. Nao e necessario nenhum `docker-compose up`
antes de rodá-los — apenas o Docker daemon precisa estar ativo. Cobrem, contra infraestrutura
real: o fluxo HTTP completo de autenticacao (registro, login, MFA, refresh), replay de TOTP,
reuso de refresh token com revogacao de familia, concorrencia de insercao idempotente e de
revogacao de token no PostgreSQL, o guard de idempotencia no Redis, e o pipeline de cobranca
publicando/consumindo via RabbitMQ real — incluindo entrega duplicada da mesma mensagem.

## Endpoints

| Metodo | Rota                                | Auth         | Descricao                     |
|--------|-------------------------------------|--------------|-------------------------------|
| POST   | `/auth/register`                    | -            | Registrar usuario + MFA setup |
| POST   | `/auth/login`                       | -            | Login (retorna partial token) |
| POST   | `/auth/mfa/verify`                  | mfa_pending  | Verifica TOTP, retorna tokens |
| POST   | `/auth/refresh`                     | -            | Refresh token pair            |
| POST   | `/subscriptions`                    | user         | Criar subscription            |
| GET    | `/subscriptions/{id}`               | user         | Consultar subscription        |
| POST   | `/billing/charge/{subscriptionId}`  | user         | Disparar cobranca             |
| GET    | `/billing/{subscriptionId}/attempts`| user         | Listar tentativas             |

## Decisoes Tecnicas

### ADR-001: Argon2id vs BCrypt

**Decisao:** Argon2id.
**Motivo:** Resistente a ataques GPU e side-channel. Recomendado pelo OWASP como primeira opcao. BCrypt eh aceitavel, mas Argon2id oferece parametrizacao de memoria que dificulta ataques em hardware especializado.

### ADR-002: RSA vs HMAC para JWT

**Decisao:** RSA (RS256).
**Motivo:** Permite que servicos validem tokens sem conhecer a chave privada. Em arquitetura de microsservicos, a chave publica pode ser distribuida livremente. HMAC exigiria compartilhar o segredo com todos os servicos.

### ADR-003: AES-256-GCM vs AES-CBC

**Decisao:** AES-256-GCM.
**Motivo:** GCM fornece autenticacao integrada (AEAD), prevenindo ataques de padding oracle que afetam CBC. Tambem eh mais performatico em hardware moderno com instrucoes AES-NI.

## Roadmap

- [x] Implementar logica de negocio nos Handlers
- [x] Migrations do Entity Framework
- [x] Observabilidade com OpenTelemetry
- [x] Rate limiting na API (endpoints de `/auth/*`)
- [x] Testes de integracao com Testcontainers (PostgreSQL, Redis, RabbitMQ) + WebApplicationFactory
- [x] Central Package Management (`Directory.Packages.props`) — elimina conflito de versao do EF Core
- [ ] Integracao real com Stripe Sandbox (proxima etapa; hoje `FakePaymentGateway` sempre retorna sucesso)
- [ ] Retry policy com Polly para gateways de pagamento
- [ ] External Secrets Operator para K8s (hoje `k8s/secret.yaml` usa placeholders)
- [ ] Endpoint `POST /auth/logout`
- [ ] `AuditLog` persistente (tabela/entidade ainda nao existe)

Ver [`docs/`](docs/) para o detalhamento de cada fluxo (autenticacao, cobranca, criptografia, MFA,
persistencia, regras de seguranca, observabilidade) e o estado real de cada um.

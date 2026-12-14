# Fluxo de Cobrança — BillingEngine

> **Status:** Ativo · **Versão:** 2.0 · **Última revisão:** 2026-12-14

---

## 1. Objetivo

Documentar o fluxo de cobrança recorrente do BillingEngine: como uma cobrança é disparada,
processada de forma assíncrona, protegida contra duplicatas (idempotência) e como o resultado
é persistido.

---

## 2. Justificativa Técnica

### Por que RabbitMQ + Worker em vez de processamento síncrono?

- **Resiliência**: O gateway de pagamento pode estar lento ou indisponível. Publicar uma mensagem
  é instantâneo; o processamento acontece quando possível.
- **Desacoplamento**: A API retorna `202 Accepted` imediatamente — o usuário não espera o gateway.
- **Retry automático**: MassTransit gerencia filas de retry para falhas transientes.
- **Escalabilidade**: Múltiplas instâncias do Worker podem processar cobranças em paralelo.

### Por que idempotência em dois níveis?

| Nível | Onde | Chave | Propósito | Natureza |
|---|---|---|---|---|
| **Banco** | `Billings.IdempotencyKey` (índice único) + `Billing.Status == Paid` | `billing:{subId}:{yyyyMMdd}` | Garante no máximo um `Billing` por assinatura/dia, e que uma vez pago nunca é reprocessado | **Permanente** — sobrevive a reinícios, expiração de cache, dias |
| **Redis** | `billing-inflight:{key}` | Mesma chave | Faz entregas *concorrentes* da mesma mensagem colidirem (uma delas lança e deixa o MassTransit reentregar depois) em vez de cobrar duas vezes em paralelo | **Transitório** — TTL de 5 min, é só um "mutex" de curta duração |

O insert do `Billing` usa `AddIfAbsentByIdempotencyKeyAsync`, um insert condicional que
captura a violação de unicidade do PostgreSQL (SQLSTATE `23505`) em vez de fazer
"verifica-depois-insere" — isso fecha a race entre duas chamadas concorrentes de
`TriggerBilling` (coberto por `PostgresRepositoryConcurrencyTests` contra PostgreSQL real).

---

## 3. Arquitetura

```
Cliente          API                   RabbitMQ        Worker               PostgreSQL
  │               │                      │                │                    │
  │ POST /billing  │                      │                │                    │
  │ /charge/{id}  │                      │                │                    │
  │──────────────>│                      │                │                    │
  │               │── TriggerBillingHandler              │                    │
  │               │    ├── Verifica IDOR (customerId)    │                    │
  │               │    ├── Verifica subscription.Active  │                    │
  │               │    ├── Checa idempotência no BD      │────────────────────>│
  │               │    ├── Cria Billing (Pending)        │────────────────────>│
  │               │    └── Publica BillingRequested ─────>│                    │
  │ 202 Accepted  │                      │                │                    │
  │<──────────────│                      │                │                    │
  │               │                      │                │                    │
  │               │                      │ BillingRequested                    │
  │               │                      │──────────────->│                    │
  │               │                      │                │── Checa Redis       │
  │               │                      │                │   (SetIfNotExists) │
  │               │                      │                │── Busca Billing ───>│
  │               │                      │                │── Busca Subscription>│
  │               │                      │                │── Busca Plan ───────>│
  │               │                      │                │── Cria Attempt ─────>│
  │               │                      │                │── ChargeAsync()     │
  │               │                      │                │── Atualiza Attempt──>│
  │               │                      │                │── Atualiza Billing──>│
  │               │                      │                │── Atualiza NextDate─>│
```

### Scanner Loop (Worker)

```
Worker.ExecuteAsync()
  └── a cada 1 minuto:
       ├── GetDueForBillingAsync(DateTime.UtcNow)
       └── para cada assinatura vencida:
            └── TriggerBillingCommand(subscriptionId, RequestingUserId=null)
                 └── TriggerBillingHandler (sem IDOR check — contexto de sistema)
```

---

## 4. Regras de Negócio

### `POST /billing/charge/{subscriptionId}` (API)

1. Requer autenticação (role `user`)
2. `userId` extraído do JWT — IDOR: apenas o dono da assinatura pode disparar cobrança
3. Assinatura deve estar com status `Active`
4. **Idempotência por dia**: chave `billing:{subscriptionId}:{yyyyMMdd}` — apenas uma cobrança por dia
5. Se billing com essa chave já existir: retorna `202 Accepted` silenciosamente (idempotente)
6. Cria `Billing` com status `Pending` e publica `BillingRequested`

### `BillingRequestedConsumer` (Worker)

1. Carrega o `Billing` pela `IdempotencyKey` da mensagem; se não existir, loga e sai (não lança)
2. **Marcador permanente**: se `Billing.Status == Paid`, a entrega é um no-op — cobre o caso
   de uma mensagem antiga sendo reentregue dias depois, quando qualquer guarda em Redis já
   teria expirado
3. **Guarda de concorrência** (Redis): `SetIfNotExistsAsync("billing-inflight:{key}", TTL=5min)`
   - Se retornar `false` (outra entrega da mesma mensagem já está em andamento agora):
     lança `InvalidOperationException` para que o MassTransit reentregue mais tarde,
     em vez de cobrar em paralelo
   - Se retornar `true`: segue o processamento
4. Carrega `Subscription` e `Plan` do banco
5. Cria `BillingAttempt` com status `Processing`
6. Chama `IPaymentGateway.ChargeAsync()`
7. **Sucesso**: `Attempt.Complete()`, `Billing.MarkAsPaid()` e o avanço de `NextBillingDate`
   são confirmados **em uma única transação EF Core** (`BeginTransactionAsync`/`CommitAsync`)
   — uma falha entre o sucesso do gateway e qualquer um desses três saves não deixa a
   assinatura em estado inconsistente
8. **Falha** (gateway retorna insucesso, ou lança exceção): `Attempt.Fail(code, reason)`,
   `Billing.MarkAsFailed()` — `NextBillingDate` **não** avança
9. `NextBillingDate` é avançado por `plan.BillingCycle.IntervalDays` a partir da **data atual**
   da assinatura (não de `UtcNow`), evitando drift de ciclo

### Scanner Loop

1. Roda a cada 60 segundos
2. Busca todas as assinaturas `Active` com `NextBillingDate <= DateTime.UtcNow`
3. Para cada uma, dispara `TriggerBillingCommand` sem `RequestingUserId` (contexto de sistema)
4. Erros por assinatura são logados mas não param o loop

---

## 5. Idempotência em detalhe

```
Cenário: mensagem processada duas vezes (retry de RabbitMQ)

1ª entrega:
  SetIfNotExistsAsync("billing-processed:billing:sub-1:20261012", 24h) → true (nova)
  → processa normalmente

2ª entrega (retry):
  SetIfNotExistsAsync("billing-processed:billing:sub-1:20261012", 24h) → false (já existe)
  → log "already processed" → return (sem cobrança dupla)
```

```
Cenário: API chamada duas vezes no mesmo dia

1ª chamada:
  GetByIdempotencyKeyAsync("billing:sub-1:20261012") → null
  → cria Billing → publica BillingRequested

2ª chamada:
  GetByIdempotencyKeyAsync("billing:sub-1:20261012") → Billing existente
  → retorna 202 sem criar novo Billing
```

---

## 6. Configuração

```json
"ConnectionStrings": {
  "Postgres": "Host=...;Database=billing;..."
},
"RabbitMQ": {
  "Host":     "localhost",
  "Username": "guest",
  "Password": "guest"
},
"Redis": {
  "ConnectionString": "localhost:6379"
}
```

### appsettings.json (Worker)

```json
{
  "ConnectionStrings": {
    "Postgres": "Host=localhost;Port=5432;Database=billing;Username=billing;Password=billing"
  },
  "RabbitMQ": {
    "Host":     "localhost",
    "Username": "guest",
    "Password": "guest"
  },
  "Redis": {
    "ConnectionString": "localhost:6379"
  }
}
```

---

## 7. Cuidados de Segurança

| Risco | Mitigação |
|---|---|
| Double-charge (cobrança dupla, mesma mensagem entregue 2x) | Marcador permanente `Billing.Status == Paid` no banco + guarda transitória no Redis para entregas concorrentes — coberto por `BillingWorkerPipelineTests.Publishing_TheSameBillingRequestedEvent_Twice_ChargesTheGatewayOnlyOnce` publicando duas vezes em um RabbitMQ real |
| Double-insert (duas chamadas concorrentes de `TriggerBilling` para o mesmo dia) | Insert condicional captura violação de unicidade do PostgreSQL — coberto por `PostgresRepositoryConcurrencyTests` com duas conexões reais disputando a mesma chave |
| IDOR (disparo para assinatura alheia) | `TriggerBillingCommand.RequestingUserId` valida ownership |
| Retry storm do RabbitMQ | Idempotência no consumer — retries são no-ops |
| Gateway timeout | MassTransit retry policy (configurável) |
| Ciclo de billing desalinhado | `NextBillingDate` avança a partir da data anterior (não de UtcNow) |
| Crash entre sucesso do gateway e persistência | Attempt + Billing + Subscription são salvos em uma única transação EF Core |

---

## 8. Limitações Conhecidas

- `FakePaymentGateway` sempre retorna sucesso — gateway real (Stripe Sandbox) é a próxima etapa,
  fora do escopo desta rodada de estabilização
- Não há política de retry configurada no MassTransit (usa o default) — pendente
- Não há monitoramento de falhas em série (suspensão automática de assinatura após N falhas) — pendente
- `ScanInterval` hardcoded em 1 minuto — não configurável via `appsettings.json`
- Sem dead-letter queue configurada para mensagens que falham após todos os retries
- Os testes de integração contra RabbitMQ publicam diretamente via `IMessageBus` para simular
  reentrega duplicada; não reproduzem um reinício real de consumer a meio de processamento

---

## 9. Histórico de Alterações

| Data       | Versão | Autor                | Descrição |
|------------|--------|----------------------|-----------|
| 2026-10-12 | 1.0    | Equipe BillingEngine | Criação — TriggerBillingHandler, BillingRequestedConsumer, Worker scanner loop, RabbitMqMessageBus, RedisIdempotencyService implementados |
| 2026-12-14 | 2.0    | Equipe BillingEngine | Insert idempotente por violação de unicidade do PostgreSQL (`AddIfAbsentByIdempotencyKeyAsync`); `Billing.Status == Paid` como marcador permanente de idempotência; guarda de concorrência no Redis com TTL de 5 min (antes 24h "already processed"); commit atômico de Attempt+Billing+Subscription em uma transação; cobertura por testes de integração contra PostgreSQL, Redis e RabbitMQ reais (Testcontainers) |

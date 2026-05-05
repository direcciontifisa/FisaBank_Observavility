# FisaBank — Observabilidad con Docker

## Un solo comando

```bash
docker compose up --build
```

Levanta 4 contenedores:

| Servicio | URL | Para qué |
|----------|-----|----------|
| FisaBank.Api | http://localhost:5000/swagger | La API |
| Seq | http://localhost:5341 | Logs + Trazas |
| Prometheus | http://localhost:9090 | Métricas + Alertas |
| Grafana | http://localhost:3000 | Dashboards |

---

## Qué muestra cada herramienta

### SEQ — http://localhost:5341
Ve exactamente qué pasó, quién, cuándo, desde dónde.

Queries útiles:
```
SourceContext = 'FISABANK.AUDIT'
@Message like '%[BOLA]%'
@Message like '%LOGIN_FAIL%'
@Message like '%[MASS_ASSIGN]%'
@Level = 'Error'
```

### PROMETHEUS — http://localhost:9090
Conteos y tasas numéricas. Verificar en /targets que fisabank-api diga State: UP.

Queries útiles en /graph:
```promql
fisabank_login_attempts_total
fisabank_bola_access_total
rate(http_requests_total{app="fisabank"}[1m])
histogram_quantile(0.95, rate(http_request_duration_seconds_bucket{app="fisabank"}[5m]))
```

Alertas en /alerts — se activan automáticamente.

### GRAFANA — http://localhost:3000 (admin/admin)
Dashboard pre-cargado: Dashboards → FisaBank — Observabilidad

---

## Demo en clase

```bash
# Login exitoso
curl -X POST http://localhost:5000/api/auth/login \
  -H "Content-Type: application/json" \
  -d '{"email":"carlos@fisabank.com","password":"Carlos123!"}'

# Login fallido (5 veces para ver brute force)
curl -X POST http://localhost:5000/api/auth/login \
  -H "Content-Type: application/json" \
  -d '{"email":"carlos@fisabank.com","password":"wrong"}'

# BOLA — contrato ajeno con token de Carlos
curl http://localhost:5000/api/contracts/5 \
  -H "Authorization: Bearer TOKEN_CARLOS"

# Mass Assignment
curl -X POST http://localhost:5000/api/commissions \
  -H "Authorization: Bearer TOKEN_CARLOS" \
  -H "Content-Type: application/json" \
  -d '{"contractId":1,"dealershipId":1,"amount":5000000,"status":"approved"}'
```

Ver en Seq → Prometheus → Grafana cómo cada llamada genera eventos, métricas y paneles.

---

## Comandos Docker

```bash
docker compose up --build        # primera vez
docker compose up -d             # en background
docker compose logs -f fisabank-api  # ver logs
docker compose ps                # estado
docker compose down              # detener
docker compose down -v           # detener + borrar datos
docker compose up --build fisabank-api  # rebuild solo la API
```

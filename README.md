# Hệ thống Đăng ký Học phần Thời gian thực (.NET 10)

Hệ thống phân tán mô phỏng cổng đăng ký học phần theo thời gian thực với kiến trúc tách biệt dữ liệu theo service:
- [`src/Registration.Api`](./src/Registration.Api/) — REST API (`/api/*`), điều phối Saga đăng ký/hủy, Recovery Worker, Outbox Publisher, sở hữu `registration_db`
- [`src/CourseCapacity.Service`](./src/CourseCapacity.Service/) — gRPC Server (`coursecapacity.v1.CourseCapacity`), xử lý giữ/trả chỗ nguyên tử (`FOR UPDATE` + conditional `UPDATE`), sở hữu `capacity_db`
- [`src/Notification.Service`](./src/Notification.Service/) — RabbitMQ Consumer (`registration.notification.queue`) + SignalR Hub (`/hubs/courses`)
- [`src/Audit.Worker`](./src/Audit.Worker/) — RabbitMQ Consumer (`registration.audit.queue`) + Idempotent Audit Log (`processed_events`), sở hữu `audit_db`
- [`src/Student.Web`](./src/Student.Web/) — Giao diện Web client (REST + `@microsoft/signalr` cục bộ + monotonic `capacityVersion` guard + reconnect snapshot sync)
- [`src/Shared.Contracts`](./src/Shared.Contracts/) — `.proto`, `RegistrationEventEnvelope`, `CourseUpdatedMessage`, `ApiProblemDetails`, `CorrelationConstants`

---

## Trạng thái hiện tại: Hoàn thành code & đóng gói Docker Giai đoạn 3–6 (Chờ chạy đối chứng khi bật Docker Desktop)

### Tổng hợp theo giai đoạn
- [x] **Giai đoạn 1–2 (Phân tích, Thiết kế & Skeleton):**
  - Đóng băng Contract v1 trong [`docs/contracts/`](./docs/contracts/) (`openapi-v1.yaml`, `course_capacity.proto`, `event-schema-v1.json`, `signalr-v1.md`)
  - Hoàn thiện DDL & dữ liệu seed 3 DB cô lập trong [`deploy/postgres/init/01-init-databases.sql`](./deploy/postgres/init/01-init-databases.sql)
  - Cấu hình Topology RabbitMQ trong [`deploy/rabbitmq/definitions.json`](./deploy/rabbitmq/definitions.json)
  - Khởi tạo Solution `.NET 10` ([`course-registration-system.slnx`](./course-registration-system.slnx))
- [x] **Giai đoạn 3 — Core Services (đã merge vào `develop`):**
  - `CourseCapacity.Service`: [`PostgresCourseCapacityRepository.cs`](./src/CourseCapacity.Service/Persistence/PostgresCourseCapacityRepository.cs) (`ListCoursesAsync`, `GetCourseAsync`, `ReserveSeatAsync` nguyên tử có điều kiện, `ReleaseSeatAsync` idempotent), log `Operation`/`Result`/`DurationMs` trong [`CourseCapacityGrpcService.cs`](./src/CourseCapacity.Service/Grpc/CourseCapacityGrpcService.cs), DB readiness check tại `/health/ready`
  - `Registration.Api`: [`PostgresRegistrationRepository.cs`](./src/Registration.Api/Infrastructure/PostgresRegistrationRepository.cs), [`RegistrationSagaService.cs`](./src/Registration.Api/Application/RegistrationSagaService.cs), [`RegistrationRecoveryWorker.cs`](./src/Registration.Api/Application/RegistrationRecoveryWorker.cs), 5 REST endpoints trong [`RegistrationEndpoints.cs`](./src/Registration.Api/Endpoints/RegistrationEndpoints.cs) (`GET /api/courses`, `GET /api/courses/{id}`, `POST /api/registrations`, `DELETE /api/registrations/{id}`, `GET /api/students/{studentId}/registrations`)
- [x] **Giai đoạn 4 — Messaging & Realtime (đã merge vào `develop`):**
  - `Registration.Api`: [`PostgresOutboxRepository.cs`](./src/Registration.Api/Messaging/PostgresOutboxRepository.cs) (`SELECT ... FOR UPDATE SKIP LOCKED` + lease 30s), [`OutboxPublisherWorker.cs`](./src/Registration.Api/Messaging/OutboxPublisherWorker.cs) (RabbitMQ `7.1.2` Publisher Confirms + exponential backoff)
  - `Audit.Worker`: [`PostgresAuditRepository.cs`](./src/Audit.Worker/Persistence/PostgresAuditRepository.cs) (transaction `processed_events ON CONFLICT DO NOTHING` + `audit_logs`), [`AuditEventConsumerWorker.cs`](./src/Audit.Worker/Consumers/AuditEventConsumerWorker.cs) (`BasicAckAsync` sau commit, `BasicNackAsync` khi JSON lỗi)
  - `Notification.Service`: [`CourseEventConsumerWorker.cs`](./src/Notification.Service/Consumers/CourseEventConsumerWorker.cs) + [`CourseHub.cs`](./src/Notification.Service/Hubs/CourseHub.cs) phát `courseUpdated` tới group `course:{courseId}`
- [x] **Giai đoạn 5 — Client `Student.Web` (đã commit trên `feature/student-web` và merge vào `develop`):**
  - Giao diện 3 khu vực + Nhật ký đồng bộ Realtime/Correlation ID tại [`index.html`](./src/Student.Web/wwwroot/index.html) & [`styles.css`](./src/Student.Web/wwwroot/styles.css)
  - Logic client tại [`app.js`](./src/Student.Web/wwwroot/app.js): nạp `/config.json`, gắn `Idempotency-Key` & `X-Correlation-ID`, host cục bộ `@microsoft/signalr` tại [`signalr.min.js`](./src/Student.Web/wwwroot/lib/signalr/signalr.min.js), guard đơn điệu `shouldApplyCourseUpdate`, tự động `SubscribeCourse` và tải lại snapshot REST khi `onreconnected`
  - Bổ sung `.WithExposedHeaders("X-Correlation-ID")` vào CORS của [`Registration.Api/Program.cs`](./src/Registration.Api/Program.cs)
- [x] **Giai đoạn 6 — Hardening & Docker Packaging (trên nhánh `feature/hardening-docker` → `develop`):**
  - Viết `Dockerfile` multi-stage riêng cho 5 service trong `src/` + [`.dockerignore`](./.dockerignore) và [`docker-compose.yml`](./docker-compose.yml) ở root (network `backend`, image tag cố định, `healthcheck` HTTP qua [`HealthCheckCli.cs`](./src/Shared.Contracts/Observability/HealthCheckCli.cs))
  - Chuẩn hóa Structured Logging UTC (`Timestamp`, `Level`, `Service`, `Operation`, `CorrelationId`, `RegistrationId`/`CourseId`, `Result`/`ErrorCode`, `DurationMs`) trên 4 backend service và ẩn chi tiết ngoại lệ thô ở `/health/ready`
  - Bổ sung [`Stage6HardeningTests.cs`](./tests/IntegrationTests/Stage6HardeningTests.cs) và script đối chứng Docker/E2E [`scripts/verify-stage6.ps1`](./scripts/verify-stage6.ps1)
- [ ] **Nghiệm thu chạy container thật (Gate G3–G6):** Bật Docker Desktop, chạy `docker compose up --build -d` + `.\scripts\verify-stage6.ps1` và kiểm thử 2 tab trình duyệt thật.

> Xem chi tiết tiêu chí từng Gate và danh sách việc Giai đoạn 6 tại [`docs/IMPLEMENTATION_ROADMAP.md`](./docs/IMPLEMENTATION_ROADMAP.md).

---

## Cấu trúc thư mục

```text
course-registration-system/
├── .dockerignore
├── .env.example
├── README.md
├── course-registration-system.slnx
├── docker-compose.yml
├── deploy/
│   ├── postgres/init/01-init-databases.sql
│   └── rabbitmq/definitions.json
├── docs/
│   ├── IMPLEMENTATION_ROADMAP.md
│   └── contracts/
│       ├── course_capacity.proto
│       ├── event-schema-v1.json
│       ├── openapi-v1.yaml
│       └── signalr-v1.md
├── scripts/
│   └── verify-stage6.ps1
├── src/
│   ├── Audit.Worker/
│   ├── CourseCapacity.Service/
│   ├── Notification.Service/
│   ├── Registration.Api/
│   ├── Shared.Contracts/
│   └── Student.Web/
└── tests/
    ├── Capacity.UnitTests/
    ├── IntegrationTests/
    └── Registration.UnitTests/
```

---

## Cổng dịch vụ & Biến môi trường quy ước (theo `.env.example`)

| Service | Port mặc định | Giao thức / Vai trò | Biến môi trường chính |
|---|---|---|---|
| `Registration.Api` | `8080` | HTTP/1 REST API (`/api/*`), `/health/*` | `ConnectionStrings__Registration`, `Services__CapacityGrpc`, `RabbitMQ__*` |
| `CourseCapacity.Service` | `8081` (gRPC), `8083` (Health) | HTTP/2 h2c gRPC + HTTP/1 `/health/*` | `ConnectionStrings__Capacity`, `GRPC_PORT`, `HTTP_PORT` |
| `Notification.Service` | `8082` | SignalR Hub (`/hubs/courses`), `/health/*` | `Services__CapacityGrpc`, `RabbitMQ__*`, `Cors__AllowedOrigins` |
| `Audit.Worker` | `8084` | RabbitMQ Consumer + HTTP/1 `/health/*` | `ConnectionStrings__Audit`, `RabbitMQ__*` |
| `Student.Web` | `8085` | Static UI + `/config.json` + `/health/live` | `Services__RegistrationApiPublicUrl`, `SignalR__PublicUrl` |

---

## Kiểm thử (Build, Unit/Integration Tests & JS Guard)

### 1. Build & chạy toàn bộ test `.NET 10`
```powershell
dotnet build
dotnet test --no-build
```

Kết quả kiểm thử tự động hiện tại (**28/28 Passed**):
- `tests/Registration.UnitTests`: **4/4** (`RegistrationStateMachineTests`)
- `tests/Capacity.UnitTests`: **7/7** (`CourseCapacityInvariantTests`)
- `tests/IntegrationTests`: **17/17**
  - `ContractSmokeTests` (4 tests): Topology RabbitMQ, SignalR group formatting, Event envelope JSON v1, gRPC proto codegen
  - `Stage3CoreServicesTests` (5 tests): `TC-01`–`TC-08`, Idempotency-Key replay, test tranh chỗ cuối 25 request song song trên `IT403` (1 `201 Created`, 24 `409 COURSE_FULL`), gRPC unavailable → `Pending` → `RegistrationRecoveryWorker`
  - `Stage4MessagingAndRealtimeTests` (3 tests): Outbox backoff & publish confirm, `TC-09` Audit deduplication + malformed JSON nack, `TC-10` SignalR broadcast tới 2 client đồng thời
  - `Stage5StudentWebTests` (1 test): `/config.json`, `/health/live`, `/`, `/styles.css`, `/app.js`, `/lib/signalr/signalr.min.js`
  - `Stage6HardeningTests` (4 tests): `HealthCheckCli` (`--healthcheck`) và kiểm tra cấu trúc 5 `Dockerfile` + `docker-compose.yml`

> **Lưu ý phạm vi test hiện tại:** Các bài test tích hợp `.NET` chạy trên `WebApplicationFactory` + gRPC/SignalR thật với repository test-double in-memory (`InMemoryTestDoubles.cs`), và cấu hình `docker-compose.yml` đã qua `docker compose config -q`. Để chạy đối chứng toàn bộ container PostgreSQL + RabbitMQ thật, hãy bật Docker Desktop và chạy:
> ```powershell
> Copy-Item .env.example .env
> docker compose up --build -d
> .\scripts\verify-stage6.ps1
> ```

### 2. Kiểm tra guard đơn điệu `capacityVersion` của `Student.Web` (Node.js)
```powershell
node --input-type=module -e "import assert from 'node:assert/strict'; import { shouldApplyCourseUpdate, syncCourseVersion, resetCourseVersions } from './src/Student.Web/wwwroot/app.js'; resetCourseVersions(); const c = '22222222-2222-4222-8222-222222222221'; syncCourseVersion(c, 12); assert.equal(shouldApplyCourseUpdate(c, 11), false); assert.equal(shouldApplyCourseUpdate(c, 12), false); assert.equal(shouldApplyCourseUpdate(c, 13), true); assert.equal(shouldApplyCourseUpdate(c, 13), false); console.log('JS monotonic version guard tests passed!');"
```

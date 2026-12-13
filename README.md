# Hệ thống Đăng ký Học phần Thời gian thực (.NET 10)

Hệ thống phân tán mô phỏng cổng đăng ký học phần theo thời gian thực với kiến trúc tách biệt dữ liệu theo service:
- `src/Registration.Api` — REST API (`/api/*`), điều phối Saga đăng ký/hủy, Outbox Publisher, sở hữu `registration_db`
- `src/CourseCapacity.Service` — gRPC Server (`coursecapacity.v1.CourseCapacity`), xử lý giữ/trả chỗ nguyên tử, sở hữu `capacity_db`
- `src/Notification.Service` — RabbitMQ Consumer + SignalR Hub (`/hubs/courses`)
- `src/Audit.Worker` — RabbitMQ Consumer + Idempotent Audit Log, sở hữu `audit_db`
- `src/Student.Web` — Giao diện Web client (REST + SignalR + monotonic `capacityVersion` guard)
- `src/Shared.Contracts` — `.proto`, Event envelope, SignalR DTOs, chuẩn lỗi `ApiProblemDetails`, `X-Correlation-ID`

---

## Trạng thái hiện tại: Hoàn thành Giai đoạn 2 (Thiết kế & Skeleton)

- [x] Đóng băng bộ Contract v1 trong [`docs/contracts/`](./docs/contracts/)
- [x] Hoàn thiện DDL & Seed dữ liệu 3 DB cô lập trong [`deploy/postgres/init/01-init-databases.sql`](./deploy/postgres/init/01-init-databases.sql)
- [x] Cấu hình Topology RabbitMQ trong [`deploy/rabbitmq/definitions.json`](./deploy/rabbitmq/definitions.json)
- [x] Khởi tạo Solution `.NET 10` (`course-registration-system.slnx`), 5 service + `Shared.Contracts` + 3 project test
- [x] Chuẩn hóa kiến trúc chịu tải & idempotency (xem chi tiết tại [`docs/IMPLEMENTATION_ROADMAP.md`](./docs/IMPLEMENTATION_ROADMAP.md))

> **Bước tiếp theo:** Bắt đầu **Giai đoạn 3 (Core Services)** theo hướng dẫn chi tiết trong [`docs/IMPLEMENTATION_ROADMAP.md`](./docs/IMPLEMENTATION_ROADMAP.md).

---

## Cấu trúc thư mục

- [`docs/IMPLEMENTATION_ROADMAP.md`](./docs/IMPLEMENTATION_ROADMAP.md) — Lộ trình triển khai chi tiết từ Giai đoạn 3 → 6 & tiêu chí Gate G3–G6
- `docs/contracts/` — Contract v1 (`openapi-v1.yaml`, `course_capacity.proto`, `event-schema-v1.json`, `signalr-v1.md`)
- `deploy/postgres/init/` — Khởi tạo `registration_db`, `capacity_db`, `audit_db` + dữ liệu seed
- `deploy/rabbitmq/` — Exchange `registration.events`, queue `registration.notification.queue` & `registration.audit.queue`
- `tests/` — `Registration.UnitTests`, `Capacity.UnitTests`, `IntegrationTests`

## Kiểm thử nhanh (Build & Unit/Contract Tests)

```powershell
dotnet build
dotnet test --no-build
```

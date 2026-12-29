# Lộ trình Triển khai Dự án (Từ Giai đoạn 3 → Giai đoạn 6)

Tài liệu này ghi nhận **kiến trúc đã chuẩn hóa ở Giai đoạn 2**, **trạng thái hoàn thành thực tế qua từng giai đoạn (Giai đoạn 3–5)** và **danh sách việc cần làm cho Giai đoạn 6** để nghiệm thu toàn hệ thống.

---

## 1. Các chuẩn hóa kiến trúc đã áp dụng ở Giai đoạn 2

1. **Tách biệt 3 DB & Role sở hữu (`deploy/postgres/init/01-init-databases.sql`):**
   - `registration_db` (`registration_svc`): `students`, `registrations`, `outbox_messages`
   - `capacity_db` (`capacity_svc`): `courses`, `course_reservations`
   - `audit_db` (`audit_svc`): `processed_events`, `audit_logs` (có `correlation_id` + index tra cứu nhanh)
2. **Chống trùng & Idempotency đa tầng:**
   - HTTP: `registrations.idempotency_key` + `uq_registrations_idempotency_key`
   - Trùng lớp đang hiệu lực: `uq_registrations_active_student_course` (`WHERE status IN ('Pending', 'Confirmed')`)
   - gRPC: `course_reservations.registration_id` (PK) đảm bảo retry `ReserveSeat`/`ReleaseSeat` không trừ/cộng chỗ 2 lần
   - RabbitMQ: `processed_events.event_id` (PK) chống ghi trùng audit
3. **Tối ưu hiệu năng & khả năng mở rộng (Scale-ready):**
   - `ix_registrations_stuck_recovery`: index cho worker phục hồi bản ghi treo `Pending` / `Cancelling`
   - `ix_outbox_ready_to_publish`: index theo `(next_retry_at, created_at) WHERE published_at IS NULL`
   - `IOutboxRepository.ClaimReadyBatchAsync`: thiết kế cho `SELECT ... FOR UPDATE SKIP LOCKED` để chạy nhiều replica `Registration.Api` không bị bắn trùng event
   - Repository đăng ký `Scoped` (tránh captive dependency khi nối `NpgsqlDataSource`/DB context)
4. **Hạ tầng gRPC / SignalR / Problem Details:**
   - `CourseCapacity.Service` tách port `8081` (`Http2` h2c cho gRPC) và `8083` (`Http1` cho `/health/live`, `/health/ready`)
   - `Registration.Api` chuẩn hóa map `RpcException` sang `ApiProblemDetails` (`503`/`504`) kèm `X-Correlation-ID`, và expose `X-Correlation-ID` qua CORS cho `Student.Web`
   - `Notification.Service` cấu hình CORS theo `Cors:AllowedOrigins` và chặn lộ lỗi nội bộ gRPC qua `HubException`

---

## 2. Giai đoạn 3 — Core Services (Tuần 2) | Gate G3

### 2.1. `CourseCapacity.Service` (Nhánh `feature/capacity` — đã merge `develop`)
- [x] Thêm package `Npgsql` (`9.0.3`) vào `CourseCapacity.Service.csproj`.
- [x] Đăng ký `NpgsqlDataSource` Singleton từ `ConnectionStrings:Capacity` + kiểm tra kết nối DB tại `/health/ready`.
- [x] Thay `UnimplementedCourseCapacityRepository` bằng `PostgresCourseCapacityRepository`:
  - `ListCoursesAsync`: query `courses` phân trang `ORDER BY course_code LIMIT @pageSize OFFSET @offset` + `COUNT(*)`.
  - `GetCourseAsync`: query `courses WHERE id = @courseId`.
  - `ReserveSeatAsync` (**nguyên tử, transaction ngắn**):
    1. Kiểm tra `course_reservations WHERE registration_id = @registrationId FOR UPDATE`:
       - Nếu đã `Reserved` cùng `course_id` → trả `OK` kèm trạng thái hiện tại (idempotent).
       - Nếu đã `Released` → trả `ALREADY_RELEASED`.
       - Nếu `course_id` khác → trả `REGISTRATION_COURSE_MISMATCH`.
    2. Thực hiện cập nhật nguyên tử có điều kiện:
       ```sql
       UPDATE courses
       SET registered_count = registered_count + 1,
           version = version + 1
       WHERE id = @courseId AND registered_count < capacity
       RETURNING capacity - registered_count AS remaining_seats, version;
       ```
       - Nếu 0 dòng cập nhật → kiểm tra lớp tồn tại không (`COURSE_NOT_FOUND` vs `COURSE_FULL`).
    3. `INSERT INTO course_reservations (registration_id, course_id, status) VALUES (@registrationId, @courseId, 'Reserved')` trong cùng transaction (bắt race PK `23505` và retry 1 lần) → commit.
  - `ReleaseSeatAsync`:
    1. Kiểm tra `course_reservations WHERE registration_id = @registrationId FOR UPDATE`:
       - Không có → trả `RESERVATION_NOT_FOUND`.
       - Nếu `status = 'Released'` → trả `ALREADY_RELEASED` (idempotent, **không** giảm `registered_count`).
       - Nếu `course_id` khác → trả `REGISTRATION_COURSE_MISMATCH`.
    2. Cập nhật `course_reservations` sang `Released` + `released_at = NOW()`.
    3. `UPDATE courses SET registered_count = registered_count - 1, version = version + 1 WHERE id = @courseId AND registered_count > 0 RETURNING ...` → commit.
- [x] Bổ sung structured log (`ServiceName`, `Operation`, `CorrelationId`, `RegistrationId`, `CourseId`, `Result`, `RemainingSeats`, `CapacityVersion`, `DurationMs`) trong `CourseCapacityGrpcService.cs`.

### 2.2. `Registration.Api` (Nhánh `feature/registration` — đã merge `develop`)
- [x] Thêm `Npgsql` (`9.0.3`) và đăng ký `NpgsqlDataSource` Singleton từ `ConnectionStrings:Registration` + kiểm tra kết nối DB tại `/health/ready`.
- [x] Tạo `PostgresRegistrationRepository` (bắt `23505` phân biệt `uq_registrations_active_student_course` và `uq_registrations_idempotency_key`; ghi `outbox_messages` trong cùng transaction khi chuyển `Confirmed` / `Cancelled`).
- [x] Tạo `RegistrationSagaService` điều phối `ReserveAndCompleteAsync` và `ReleaseAndCompleteAsync`.
- [x] Hoàn thiện 3 endpoint còn lại trong `RegistrationEndpoints.cs`:
  - `POST /api/registrations`: validate UUID, kiểm tra `StudentExistsAsync` (`404 STUDENT_NOT_FOUND`), xử lý replay `Idempotency-Key`, tạo `Pending` (`409 DUPLICATE_REGISTRATION` khi trùng lớp), gọi gRPC `ReserveSeat` → `201 Created` / `409 COURSE_FULL` / `404 COURSE_NOT_FOUND` / `503`–`504`.
  - `DELETE /api/registrations/{id}`: trả `200 OK` idempotent nếu đã `Cancelled`, gọi `TryBeginCancelAsync`, gọi gRPC `ReleaseSeat`, chuyển `Cancelled` + ghi `OutboxMessage` trong cùng transaction.
  - `GET /api/students/{studentId}/registrations?status=active|all`: truy vấn danh sách đăng ký và làm giàu `CourseCode`/`CourseName` qua `ICapacityGrpcClient.GetCourseAsync`.
- [x] Thêm `RegistrationRecoveryWorker` định kỳ quét `GetStuckRegistrationsAsync` (`Pending` / `Cancelling` quá 15s) và retry gRPC với cùng `registrationId`.

### 2.3. Tiêu chí nghiệm thu Gate G3
- [x] **Kiểm thử tự động (In-memory + TestHost gRPC thật):** `Stage3CoreServicesTests` pass `TC-01` → `TC-08`, test tranh chỗ cuối 25 request song song trên `IT403` (1 thành công `201`, 24 `409 COURSE_FULL`, `registered_count = 10`), và test gRPC outage → `Pending` → `RegistrationRecoveryWorker`.
- [ ] **Đối chứng PostgreSQL container thật (Mục 13.2):** chạy lại trên DB PostgreSQL thật khi bật Docker ở Giai đoạn 6.

---

## 3. Giai đoạn 4 — Messaging & Realtime (Tuần 3–4) | Gate G4

- [x] **Cài đặt `RabbitMQ.Client` (`7.1.2` async API)** vào `Registration.Api`, `Notification.Service`, `Audit.Worker`, và `Npgsql` (`9.0.3`) vào `Audit.Worker`.
- [x] **`Registration.Api` — Outbox Publisher (`PostgresOutboxRepository` + `OutboxPublisherWorker`):**
  - Poll `IOutboxRepository.ClaimReadyBatchAsync` bằng `CTE + FOR UPDATE SKIP LOCKED` kèm visibility lease 30s (`next_retry_at`).
  - Khai báo exchange `registration.events` (`topic`, `durable: true`).
  - Publish message persistent (`Persistent = true`) với `Publisher Confirm` bật sẵn (`publisherConfirmationsEnabled: true`, `publisherConfirmationTrackingEnabled: true`); **chỉ gọi `MarkPublishedAsync` sau khi broker xác nhận**.
  - Khi lỗi: gọi `MarkRetryFailedAsync` với exponential backoff (`next_retry_at`).
- [x] **`Audit.Worker` (Nhánh `feature/messaging` — đã merge `develop`):**
  - Implement `PostgresAuditRepository.TryRecordAuditAsync` (`INSERT INTO processed_events ... ON CONFLICT (event_id) DO NOTHING`, chỉ chèn `audit_logs` khi chèn mới thành công trong cùng 1 transaction).
  - `AuditEventConsumerWorker` khai báo `registration.audit.queue` bind vào `registration.events` (`registration.created`, `registration.cancelled`), dùng `BasicAckAsync` **chỉ sau khi DB commit thành công** và `BasicNackAsync(..., requeue: false)` khi JSON không hợp lệ.
- [x] **`Notification.Service` (Nhánh `feature/messaging` — đã merge `develop`):**
  - `CourseEventConsumerWorker` khai báo `registration.notification.queue` bind vào `registration.events`, consume `RegistrationEventEnvelope`, gọi `BroadcastCourseUpdatedAsync`, và `BasicAckAsync` sau khi phát SignalR.
- [x] **Kiểm thử tự động Gate G4 (`Stage4MessagingAndRealtimeTests`):**
  - `OutboxPublisher_RetriesWithBackoffOnFailure_AndMarksPublishedOnlyAfterConfirm`: Passed.
  - `TC09_AuditConsumer_DeduplicatesRepeatedEventId_AndRejectsMalformedJson`: Passed.
  - `TC10_NotificationService_BroadcastsRealtimeCourseUpdateToMultipleSubscribedClients`: Passed (2 client SignalR cùng nhận `courseUpdated`).
- [ ] **Đối chứng RabbitMQ + Postgres container thật:** kiểm tra 2 queue trên RabbitMQ Management UI & `audit_logs` trong `audit_db` ở Giai đoạn 6.

---

## 4. Giai đoạn 5 — Client & Tích hợp đầu cuối (Tuần 4) | Gate G5

- [x] **`Student.Web` (Nhánh `feature/student-web` — đang giữ ở working tree chưa commit theo yêu cầu):**
  - Đóng gói `@microsoft/signalr` (`10.0.0`) cục bộ tại `src/Student.Web/wwwroot/lib/signalr/signalr.min.js`.
  - Nạp runtime config từ `/config.json` (`registrationApiUrl`, `signalRHubUrl`).
  - Hiển thị 3 khu vực trong `index.html` + `styles.css`: Chọn sinh viên seed (`SV001`–`SV003` hoặc UUID tùy chọn), Danh sách lớp học phần (bộ lọc tìm kiếm + nút Đăng ký), Học phần của tôi (tab `Đang hiệu lực` / `Tất cả` + nút Hủy), kèm KPI cards và Nhật ký đồng bộ Realtime & Correlation ID.
  - Gắn `Idempotency-Key` (UUID mới cho mỗi lần bấm nút Đăng ký) và `X-Correlation-ID` lên mỗi request REST.
  - Subscribe SignalR vào các `courseId` đang hiển thị; chỉ cập nhật UI khi `shouldApplyCourseUpdate(courseId, payload.capacityVersion)` trả `true`.
  - Khi SignalR `onreconnected`: re-subscribe tất cả lớp đang mở và tải lại snapshot qua `GET /api/courses` + `GET /api/students/{studentId}/registrations`.
- [x] **Kiểm thử tự động Gate G5:**
  - `Stage5StudentWebTests`: verify `/config.json`, `/health/live`, `/`, `/styles.css`, `/app.js`, `/lib/signalr/signalr.min.js`.
  - Node ES module check: verify `shouldApplyCourseUpdate` chặn phiên bản cũ/trùng và cho phép phiên bản mới hơn.
- [ ] **Kiểm thử 2 tab trình duyệt thật (Mục 13.1 `TC-10` & Gate G5):** mở 2 tab `Student.Web` chạy cùng Docker stack ở Giai đoạn 6 để xác nhận tab 2 cập nhật không cần reload.

---

## 5. Giai đoạn 6 — Hardening, Docker & Nghiệm thu (Tuần 5) | Gate G6

- [ ] **Hoàn thiện Git nhánh Stage 5 & Docker hóa toàn hệ thống:**
  - Commit & merge `feature/student-web` vào `develop` khi người dùng xác nhận.
  - Viết `Dockerfile` multi-stage riêng cho 5 project trong `src/` (`Registration.Api`, `CourseCapacity.Service`, `Notification.Service`, `Audit.Worker`, `Student.Web`).
  - Hoàn thiện `docker-compose.yml` ở root với network `backend`, `healthcheck` cho `postgres`, `rabbitmq`, và từng service `.NET`, pin image tag cụ thể (không dùng `latest`), khớp 100% biến môi trường với `.env.example`.
- [ ] **Structured Logging & Quan sát (Mục 12):**
  - Rà soát log thống nhất ở cả 4 backend service (`Timestamp`, `Level`, `ServiceName`, `CorrelationId`, `RegistrationId`/`CourseId`, `Operation`, `Result`/`ErrorCode`, `DurationMs`); đảm bảo không log secret/connection string.
- [ ] **Kiểm thử tải & lỗi phân tán trên Docker thật (Mục 13.2 & 13.3):**
  1. Test tranh chỗ cuối `IT403` (`capacity = 10`, `registered_count = 9`) bằng script bắn ≥ 20 request đồng thời trực tiếp vào container stack.
  2. Stop `course-capacity-service` khi gọi đăng ký → verify trả `503` / giữ `Pending` và recovery hoàn tất khi bật lại.
  3. Stop `rabbitmq` → verify `outbox_messages` giữ và publish lại khi broker lên.
  4. Stop `notification-service` → verify queue giữ và đẩy khi restart.
  5. Stop `audit-worker` → verify queue giữ và ghi log vào `audit_db` khi restart.
  6. Ngắt kết nối SignalR → verify reconnect tải lại snapshot REST.
  7. Publish trùng event cùng `EventId` → verify Audit không ghi đúp & UI không lùi `capacityVersion`.
- [ ] **Nghiệm thu cuối (Gate G6):**
  - Tạo `.env` từ `.env.example`, chạy `docker compose up --build -d` trên máy sạch, hoàn tất 100% Checklist nghiệm thu (Mục 13.4) + Checklist demo (Phụ lục B), cập nhật báo cáo & merge `develop` → `main`.

---

## 6. Bảng kiểm soát Gate & Checklist Nghiệm thu (Mục 13.4)

### 6.1. Trạng thái Gate G1–G6

| Gate | Điều kiện qua gate | Trạng thái hiện tại |
|---|---|---|
| **G1** | Chốt trạng thái đăng ký, quy tắc trùng & quy tắc sức chứa | Đạt (Giai đoạn 1–2) |
| **G2** | Đóng băng contract REST/gRPC/Event/SignalR v1 & DB schema | Đạt (Giai đoạn 2) |
| **G3** | Test tranh chỗ cuối không vượt capacity; luồng đăng ký/hủy chạy thông | Đạt (TestHost/InMemory) — Chờ verify thêm trên Postgres container ở Stage 6 |
| **G4** | RabbitMQ có 2 queue subscriber; event xử lý & audit được lưu | Đạt (Unit/Integration test) — Chờ verify thêm trên RabbitMQ container ở Stage 6 |
| **G5** | Client giao diện đầy đủ + SignalR monotonic version + reconnect sync | Đạt (Static/Contract/JS test) — Chờ test 2 tab trình duyệt trên Docker ở Stage 6 |
| **G6** | Clone repo, tạo `.env` từ `.env.example`, chạy `docker compose up --build -d` | Chưa làm (Giai đoạn 6) |

### 6.2. Checklist Nghiệm thu Đề tài (Mục 13.4)

- [x] Đủ 5 REST API tối thiểu của đề tài (`RegistrationEndpoints.cs`).
- [x] `Registration.Api` thực sự gọi `CourseCapacity.Service` bằng gRPC (`CapacityGrpcClient.cs`).
- [x] `ReserveSeat` và `ReleaseSeat` kiểm tra/giữ/trả chỗ nguyên tử (`PostgresCourseCapacityRepository.cs`).
- [x] RabbitMQ phát `RegistrationCreated` và `RegistrationCancelled` qua Transactional Outbox (`OutboxPublisherWorker.cs`).
- [x] `Notification.Service` và `Audit.Worker` có queue riêng (`registration.notification.queue`, `registration.audit.queue`) và đều xử lý sự kiện.
- [x] SignalR cập nhật số chỗ qua `/hubs/courses` & `Student.Web` không cần tải lại trang.
- [x] Có dữ liệu seed sinh viên, lớp, sức chứa, số lượng đăng ký và trạng thái đăng ký (`01-init-databases.sql`).
- [ ] Mỗi service `.NET` có `Dockerfile`; toàn hệ thống chạy bằng `docker-compose.yml` *(Giai đoạn 6)*.
- [x] Biến môi trường tách khỏi source (`.env.example` / `appsettings.json`); log theo dõi được `CorrelationId` và luồng xử lý.
- [ ] GitHub có source đầy đủ, file cấu hình, hướng dẫn README và lịch sử commit *(sau khi commit Stage 5 & hoàn thành Stage 6)*.

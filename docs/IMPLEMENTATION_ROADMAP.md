# Lộ trình Triển khai Dự án (Từ Giai đoạn 3 → Giai đoạn 6)

Tài liệu này ghi nhận **kiến trúc đã chuẩn hóa ở Giai đoạn 2** và **danh sách việc cần làm cụ thể cho các giai đoạn tiếp theo** để đội phát triển (hoặc agent) có thể bắt tay vào code ngay mà không lệch thiết kế.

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
   - `Registration.Api` chuẩn hóa map `RpcException` sang `ApiProblemDetails` (`503`/`504`) kèm `X-Correlation-ID`
   - `Notification.Service` cấu hình CORS theo `Cors:AllowedOrigins` và chặn lộ lỗi nội bộ gRPC qua `HubException`

---

## 2. Giai đoạn 3 — Core Services (Tuần 2) | Mục tiêu đạt Gate G3

### 2.1. `CourseCapacity.Service` (Nhánh `feature/capacity`)
- [x] Thêm package `Npgsql` (`9.0.3`) vào `CourseCapacity.Service.csproj`.
- [x] Đăng ký `NpgsqlDataSource` Singleton từ `ConnectionStrings:Capacity`.
- [x] Thay `UnimplementedCourseCapacityRepository` bằng `PostgresCourseCapacityRepository`:
  - `ListCoursesAsync`: query `courses` phân trang `ORDER BY course_code LIMIT @pageSize OFFSET @offset` + `COUNT(*)`.
  - `GetCourseAsync`: query `courses WHERE id = @courseId`.
  - `ReserveSeatAsync` (**bắt buộc nguyên tử, transaction ngắn**):
    1. Kiểm tra `course_reservations WHERE registration_id = @registrationId`:
       - Nếu đã `Reserved` cùng `course_id` → trả `OK` kèm trạng thái hiện tại (idempotent).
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
    3. `INSERT INTO course_reservations (registration_id, course_id, status) VALUES (@registrationId, @courseId, 'Reserved')` trong cùng transaction → commit.
  - `ReleaseSeatAsync`:
    1. Kiểm tra `course_reservations WHERE registration_id = @registrationId FOR UPDATE`:
       - Không có → trả `RESERVATION_NOT_FOUND`.
       - Nếu `status = 'Released'` → trả `ALREADY_RELEASED` (idempotent, **không** giảm `registered_count`).
       - Nếu `course_id` khác → trả `REGISTRATION_COURSE_MISMATCH`.
    2. Cập nhật `course_reservations` sang `Released` + `released_at = NOW()`.
    3. `UPDATE courses SET registered_count = registered_count - 1, version = version + 1 WHERE id = @courseId AND registered_count > 0 RETURNING ...` → commit.

### 2.2. `Registration.Api` (Nhánh `feature/registration`)
- [x] Thêm `Npgsql` (`9.0.3`) và đăng ký `NpgsqlDataSource` Singleton từ `ConnectionStrings:Registration`.
- [x] Thay `UnimplementedRegistrationRepository` bằng `PostgresRegistrationRepository`.
- [x] Hoàn thiện 3 endpoint còn lại trong `RegistrationEndpoints.cs`:
  - `POST /api/registrations`:
    1. Validate `StudentId` & `CourseId`; kiểm tra `StudentExistsAsync` (nếu không → `404 STUDENT_NOT_FOUND`).
    2. Nếu có header `Idempotency-Key` và đã tồn tại bản ghi → trả lại kết quả idempotent (không gọi gRPC trừ chỗ mới).
    3. Tạo `Registration` ở trạng thái `Pending` (bắt lỗi unique violation `23505` trên `uq_registrations_active_student_course` → trả `409 DUPLICATE_REGISTRATION`).
    4. Gọi gRPC `ReserveSeat(registrationId, courseId, correlationId)`:
       - `OK` → cập nhật `Confirmed` + ghi `OutboxMessage` (`RegistrationCreated`, `registration.created`) trong **1 DB transaction** → trả `201 Created`.
       - `COURSE_FULL` → cập nhật `Rejected` → trả `409 COURSE_FULL`.
       - `COURSE_NOT_FOUND` → cập nhật `Rejected` → trả `404 COURSE_NOT_FOUND`.
       - `Unavailable` / `DeadlineExceeded` → giữ nguyên `Pending`, trả `503`/`504` (hoặc `202` nếu xử lý recovery nền).
  - `DELETE /api/registrations/{id}`:
    1. Nếu đã `Cancelled` → trả `200 OK` (idempotent).
    2. Gọi `TryBeginCancelAsync` (`UPDATE ... SET status = 'Cancelling' WHERE id = @id AND status = 'Confirmed'`) để chặn 2 request hủy song song.
    3. Gọi gRPC `ReleaseSeat(registrationId, courseId, correlationId)` → nếu `OK` hoặc `ALREADY_RELEASED`, cập nhật `Cancelled` + ghi `OutboxMessage` (`RegistrationCancelled`, `registration.cancelled`) trong cùng transaction → trả `200 OK`.
  - `GET /api/students/{studentId}/registrations?status=active|all`:
    - Truy vấn danh sách đăng ký của sinh viên và join/làm giàu thông tin lớp từ `ICapacityGrpcClient` (hoặc batch lookup).
- [x] Thêm `RegistrationRecoveryWorker` định kỳ quét `GetStuckRegistrationsAsync` (`Pending` / `Cancelling` quá 10–15s) và retry gRPC với cùng `registrationId` để hoàn tất hoặc bù trừ.

### 2.3. Tiêu chí nghiệm thu Gate G3
- [x] Đủ 5 REST API (`TC-01` → `TC-08`) được kiểm chứng qua `WebApplicationFactory` + gRPC thật (chờ verify thêm trên PostgreSQL container khi bật Docker ở Giai đoạn 6).
- [x] Chạy **Test tranh chỗ cuối đồng thời (Mục 13.2)** với lớp `IT403` (`capacity = 10`, `registered_count = 9`): bắn 25 request song song → đúng **1** request thành công (`201`), 24 request `409 COURSE_FULL`, `registered_count = 10`.

---

## 3. Giai đoạn 4 — Messaging & Realtime (Tuần 3–4) | Mục tiêu đạt Gate G4

- [x] **Cài đặt `RabbitMQ.Client` (`7.1.2` async API):**
  - Thêm vào `Registration.Api`, `Notification.Service`, `Audit.Worker`.
- [x] **`Registration.Api` — Outbox Publisher (`BackgroundService`):**
  - Poll `IOutboxRepository.ClaimReadyBatchAsync` bằng `FOR UPDATE SKIP LOCKED`.
  - Khai báo exchange `registration.events` (`topic`, `durable: true`).
  - Publish message persistent (`Persistent = true`) với `Publisher Confirm` bật sẵn; **chỉ gọi `MarkPublishedAsync` sau khi broker xác nhận**.
  - Nếu lỗi: gọi `MarkRetryFailedAsync` với exponential backoff (`next_retry_at`).
- [x] **`Audit.Worker` (Nhánh `feature/messaging`):**
  - Implement `PostgresAuditRepository.TryRecordAuditAsync`:
    - Mở transaction → `INSERT INTO processed_events (event_id) VALUES (@eventId) ON CONFLICT DO NOTHING` → nếu ảnh hưởng `0` dòng thì commit & return `false` (skip idempotent).
    - Nếu `1` dòng → `INSERT INTO audit_logs (...)` → commit & return `true`.
  - Khai báo `registration.audit.queue` bind vào `registration.events` (`registration.created`, `registration.cancelled`), dùng `BasicAckAsync` **chỉ sau khi DB commit thành công**.
- [x] **`Notification.Service` (Nhánh `feature/messaging`):**
  - Khai báo `registration.notification.queue` bind vào `registration.events`.
  - Consume `RegistrationEventEnvelope`, gọi `BroadcastCourseUpdatedAsync`, và `BasicAckAsync` sau khi phát SignalR.
- [x] **Tiêu chí nghiệm thu Gate G4 (In-memory integration verified):** `AuditEventConsumerWorker` chống trùng `EventId` (`TC-09`); `OutboxPublisherWorker` chỉ đánh dấu đã phát sau broker confirm; SignalR đẩy `courseUpdated` tới nhiều client subscribe `course:{courseId}` (`TC-10`) (chờ verify thêm trên RabbitMQ/Postgres container ở Giai đoạn 6).

---

## 4. Giai đoạn 5 — Client & Tích hợp đầu cuối (Tuần 4) | Mục tiêu đạt Gate G5

- [ ] **`Student.Web` (Nhánh `feature/student-web`):**
  - Thêm SignalR browser client (`@microsoft/signalr`).
  - Nạp runtime config từ `/config.json` (`registrationApiUrl`, `signalRHubUrl`).
  - Hiển thị 3 khu vực: Chọn sinh viên seed, Danh sách lớp học phần (nút Đăng ký), Học phần của tôi (nút Hủy).
  - Gắn `Idempotency-Key` (UUID mới cho mỗi hành động bấm nút) và `X-Correlation-ID` lên mỗi request REST.
  - Subscribe SignalR vào các `courseId` đang hiển thị; chỉ cập nhật UI khi `shouldApplyCourseUpdate(courseId, payload.capacityVersion)` trả `true`.
  - Khi SignalR `onreconnected`: gọi lại `SubscribeCourse` và tải lại snapshot qua `GET /api/courses`.
- [ ] **Tiêu chí nghiệm thu Gate G5:** Mở 2 tab/trình duyệt theo dõi cùng 1 lớp; tab 1 đăng ký/hủy → tab 2 cập nhật số chỗ còn lại ngay lập tức không cần reload.

---

## 5. Giai đoạn 6 — Hardening, Docker & Nghiệm thu (Tuần 5) | Mục tiêu đạt Gate G6

- [ ] **Docker hóa toàn hệ thống:**
  - Viết `Dockerfile` riêng cho 5 project trong `src/`.
  - Hoàn thiện `docker-compose.yml` ở root với network `backend`, `healthcheck` cho `postgres`, `rabbitmq`, và từng service .NET, pin image tag cụ thể (không dùng `latest`).
  - Kiểm tra biến môi trường khớp 100% với `.env.example`.
- [ ] **Structured Logging & Quan sát (Mục 12):**
  - Đảm bảo log JSON/structured có đủ `Timestamp`, `Level`, `ServiceName`, `CorrelationId`, `RegistrationId`/`CourseId`, `Operation`, `Result`/`ErrorCode`, `DurationMs`; không log secret/connection string.
- [ ] **Kiểm thử lỗi phân tán (6 kịch bản Mục 13.3):**
  1. Stop `course-capacity-service` khi gọi đăng ký
  2. Stop `rabbitmq` → verify Outbox giữ và publish lại khi broker lên
  3. Stop `notification-service` → verify queue giữ và đẩy khi restart
  4. Stop `audit-worker` → verify queue giữ và ghi log khi restart
  5. Ngắt kết nối SignalR → verify reconnect tải lại snapshot REST
  6. Publish trùng event cùng `EventId` → verify Audit không ghi đúp & UI không lùi version
- [ ] **Tiêu chí nghiệm thu Gate G6:** Clone repo trên máy sạch, tạo `.env` từ `.env.example`, chạy `docker compose up --build -d` thành công và tick đạt 100% Checklist nghiệm thu (Mục 13.4) + Checklist demo (Phụ lục B).

-- PostgreSQL Initialization Script for Course Registration System
-- Enforces Service Data Ownership (Mục 3.3 & Mục 4):
--   1. registration_db -> Registration.Api (Students, Registrations, OutboxMessages)
--   2. capacity_db     -> CourseCapacity.Service (Courses, CourseReservations)
--   3. audit_db        -> Audit.Worker (ProcessedEvents, AuditLogs)

-- Create isolated service roles (change passwords in production / non-local environments)
CREATE ROLE registration_svc WITH LOGIN PASSWORD 'change_me_reg_password';
CREATE ROLE capacity_svc WITH LOGIN PASSWORD 'change_me_cap_password';
CREATE ROLE audit_svc WITH LOGIN PASSWORD 'change_me_audit_password';

CREATE DATABASE registration_db OWNER registration_svc;
CREATE DATABASE capacity_db OWNER capacity_svc;
CREATE DATABASE audit_db OWNER audit_svc;

-- ============================================================================
-- 1. REGISTRATION DATABASE
-- ============================================================================
\connect registration_db

CREATE TABLE IF NOT EXISTS students (
    id UUID PRIMARY KEY,
    student_code VARCHAR(32) NOT NULL UNIQUE,
    full_name VARCHAR(150) NOT NULL,
    email VARCHAR(200) NOT NULL
);

CREATE TABLE IF NOT EXISTS registrations (
    id UUID PRIMARY KEY,
    student_id UUID NOT NULL REFERENCES students(id),
    course_id UUID NOT NULL, -- Logical reference to capacity_db.courses(id); no cross-DB FK
    status VARCHAR(20) NOT NULL CHECK (status IN ('Pending', 'Confirmed', 'Cancelling', 'Cancelled', 'Rejected')),
    idempotency_key VARCHAR(128) NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- Prevent duplicate active/pending registration for same (student_id, course_id)
CREATE UNIQUE INDEX IF NOT EXISTS uq_registrations_active_student_course
    ON registrations (student_id, course_id)
    WHERE status IN ('Pending', 'Confirmed');

-- Support HTTP Idempotency-Key deduplication on POST /api/registrations
CREATE UNIQUE INDEX IF NOT EXISTS uq_registrations_idempotency_key
    ON registrations (student_id, idempotency_key)
    WHERE idempotency_key IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_registrations_student_status_created
    ON registrations (student_id, status, created_at DESC);

-- Support high-concurrency recovery worker scanning stuck Pending/Cancelling records
CREATE INDEX IF NOT EXISTS ix_registrations_stuck_recovery
    ON registrations (status, updated_at)
    WHERE status IN ('Pending', 'Cancelling');

-- Support querying active students enrolled in a course
CREATE INDEX IF NOT EXISTS ix_registrations_course_status
    ON registrations (course_id, status);

CREATE TABLE IF NOT EXISTS outbox_messages (
    id UUID PRIMARY KEY,
    event_type VARCHAR(64) NOT NULL,
    routing_key VARCHAR(128) NOT NULL,
    correlation_id VARCHAR(128) NOT NULL,
    payload JSONB NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    published_at TIMESTAMPTZ NULL,
    retry_count INT NOT NULL DEFAULT 0 CHECK (retry_count >= 0),
    next_retry_at TIMESTAMPTZ NULL,
    last_error TEXT NULL
);

CREATE INDEX IF NOT EXISTS ix_outbox_ready_to_publish
    ON outbox_messages (next_retry_at, created_at)
    WHERE published_at IS NULL;

ALTER TABLE students OWNER TO registration_svc;
ALTER TABLE registrations OWNER TO registration_svc;
ALTER TABLE outbox_messages OWNER TO registration_svc;

-- Seed sample students for local demo/testing (Mục 1.3)
INSERT INTO students (id, student_code, full_name, email) VALUES
    ('11111111-1111-4111-8111-111111111111', 'SV001', 'Nguyen Van An', 'an.nv@student.local'),
    ('11111111-1111-4111-8111-111111111112', 'SV002', 'Tran Thi Binh', 'binh.tt@student.local'),
    ('11111111-1111-4111-8111-111111111113', 'SV003', 'Le Hoang Cuong', 'cuong.lh@student.local')
ON CONFLICT (id) DO NOTHING;

-- ============================================================================
-- 2. CAPACITY DATABASE
-- ============================================================================
\connect capacity_db

CREATE TABLE IF NOT EXISTS courses (
    id UUID PRIMARY KEY,
    course_code VARCHAR(32) NOT NULL UNIQUE,
    course_name VARCHAR(200) NOT NULL,
    capacity INT NOT NULL CHECK (capacity > 0),
    registered_count INT NOT NULL DEFAULT 0 CHECK (registered_count >= 0 AND registered_count <= capacity),
    version BIGINT NOT NULL DEFAULT 0 CHECK (version >= 0)
);

CREATE TABLE IF NOT EXISTS course_reservations (
    registration_id UUID PRIMARY KEY,
    course_id UUID NOT NULL REFERENCES courses(id),
    status VARCHAR(20) NOT NULL CHECK (status IN ('Reserved', 'Released')),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    released_at TIMESTAMPTZ NULL
);

CREATE INDEX IF NOT EXISTS ix_course_reservations_course_status
    ON course_reservations (course_id, status);

ALTER TABLE courses OWNER TO capacity_svc;
ALTER TABLE course_reservations OWNER TO capacity_svc;

-- Seed sample courses for local demo & concurrency test (TC-01..TC-10)
INSERT INTO courses (id, course_code, course_name, capacity, registered_count, version) VALUES
    ('22222222-2222-4222-8222-222222222221', 'IT401', 'Phat trien ung dung phan tan', 40, 21, 12),
    ('22222222-2222-4222-8222-222222222222', 'IT402', 'Kien truc Microservices', 30, 30, 30),
    ('22222222-2222-4222-8222-222222222223', 'IT403', 'He thong tranh cho cuoi (Concurrency Lab)', 10, 9, 9)
ON CONFLICT (id) DO NOTHING;

-- ============================================================================
-- 3. AUDIT DATABASE
-- ============================================================================
\connect audit_db

CREATE TABLE IF NOT EXISTS processed_events (
    event_id UUID PRIMARY KEY,
    processed_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS audit_logs (
    id UUID PRIMARY KEY,
    event_id UUID NOT NULL UNIQUE,
    event_type VARCHAR(64) NOT NULL,
    correlation_id VARCHAR(128) NOT NULL,
    registration_id UUID NOT NULL,
    student_id UUID NOT NULL,
    course_id UUID NOT NULL,
    occurred_at TIMESTAMPTZ NOT NULL,
    payload JSONB NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_audit_logs_student_occurred
    ON audit_logs (student_id, occurred_at DESC);

CREATE INDEX IF NOT EXISTS ix_audit_logs_course_occurred
    ON audit_logs (course_id, occurred_at DESC);

CREATE INDEX IF NOT EXISTS ix_audit_logs_correlation
    ON audit_logs (correlation_id);

ALTER TABLE processed_events OWNER TO audit_svc;
ALTER TABLE audit_logs OWNER TO audit_svc;

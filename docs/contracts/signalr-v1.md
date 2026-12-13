# SignalR Real-Time Contract v1

## Endpoint & Group
- **Hub endpoint:** `/hubs/courses`
- **Group naming:** `course:{courseId}` (lowercase UUID string)

## Client → Server Methods
1. `SubscribeCourse(string courseId)`
   - Validates `courseId` is a valid UUID.
   - Verifies course existence via `CourseCapacity.Service` (`GetCourse`); rejects invalid/unknown course with `HubException`.
   - Adds connection to group `course:{courseId}`.
2. `UnsubscribeCourse(string courseId)`
   - Validates `courseId` is a valid UUID.
   - Removes connection from group `course:{courseId}`.

## Server → Client Events
- **Event name:** `courseUpdated`
- **Payload:**
```json
{
  "courseId": "22222222-2222-4222-8222-222222222222",
  "eventType": "RegistrationCreated",
  "remainingSeats": 18,
  "capacityVersion": 13,
  "occurredAt": "2026-12-13T10:01:00Z"
}
```

## Client Monotonic Version & Reconnect Rules
1. Client maintains `currentVersion` per `courseId` from initial REST load (`GET /api/courses` or `GET /api/courses/{id}`).
2. On receiving `courseUpdated`, client applies update **only if** `payload.capacityVersion > currentVersion`.
3. On SignalR `onreconnected`, client re-subscribes active courses and re-fetches REST snapshot to avoid stale state.

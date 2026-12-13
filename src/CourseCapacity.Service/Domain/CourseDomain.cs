namespace CourseCapacity.Service.Domain;

public enum ReservationStatus
{
    Reserved = 1,
    Released = 2
}

public sealed class Course
{
    public Guid Id { get; private set; }
    public string CourseCode { get; private set; }
    public string CourseName { get; private set; }
    public int Capacity { get; private set; }
    public int RegisteredCount { get; private set; }
    public long Version { get; private set; }

    public int RemainingSeats => Capacity - RegisteredCount;

    public Course(Guid id, string courseCode, string courseName, int capacity, int registeredCount = 0, long version = 0)
    {
        if (id == Guid.Empty) throw new ArgumentException("Course Id cannot be empty.", nameof(id));
        if (string.IsNullOrWhiteSpace(courseCode)) throw new ArgumentException("CourseCode is required.", nameof(courseCode));
        if (string.IsNullOrWhiteSpace(courseName)) throw new ArgumentException("CourseName is required.", nameof(courseName));
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be greater than 0.");
        if (registeredCount < 0 || registeredCount > capacity)
            throw new ArgumentOutOfRangeException(nameof(registeredCount), "RegisteredCount must be within [0, Capacity].");
        if (version < 0) throw new ArgumentOutOfRangeException(nameof(version), "Version cannot be negative.");

        Id = id;
        CourseCode = courseCode;
        CourseName = courseName;
        Capacity = capacity;
        RegisteredCount = registeredCount;
        Version = version;
    }

    /// <summary>
    /// Attempts to increment RegisteredCount and Version atomically within domain invariants.
    /// </summary>
    public bool TryReserveSeat()
    {
        if (RegisteredCount >= Capacity)
        {
            return false;
        }

        RegisteredCount++;
        Version++;
        return true;
    }

    /// <summary>
    /// Attempts to decrement RegisteredCount and increment Version when releasing a reserved seat.
    /// </summary>
    public bool TryReleaseSeat()
    {
        if (RegisteredCount <= 0)
        {
            return false;
        }

        RegisteredCount--;
        Version++;
        return true;
    }
}

public sealed class CourseReservation
{
    public Guid RegistrationId { get; private set; }
    public Guid CourseId { get; private set; }
    public ReservationStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? ReleasedAt { get; private set; }

    public CourseReservation(Guid registrationId, Guid courseId, DateTimeOffset now)
    {
        if (registrationId == Guid.Empty) throw new ArgumentException("RegistrationId cannot be empty.", nameof(registrationId));
        if (courseId == Guid.Empty) throw new ArgumentException("CourseId cannot be empty.", nameof(courseId));

        RegistrationId = registrationId;
        CourseId = courseId;
        Status = ReservationStatus.Reserved;
        CreatedAt = now;
    }

    public bool TryRelease(DateTimeOffset now)
    {
        if (Status == ReservationStatus.Released)
        {
            return false;
        }

        Status = ReservationStatus.Released;
        ReleasedAt = now;
        return true;
    }
}

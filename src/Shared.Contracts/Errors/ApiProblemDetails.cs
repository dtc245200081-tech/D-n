namespace Shared.Contracts.Errors;

public static class ApiErrorCodes
{
    public const string ValidationError = "VALIDATION_ERROR";
    public const string StudentNotFound = "STUDENT_NOT_FOUND";
    public const string CourseNotFound = "COURSE_NOT_FOUND";
    public const string RegistrationNotFound = "REGISTRATION_NOT_FOUND";
    public const string DuplicateRegistration = "DUPLICATE_REGISTRATION";
    public const string CourseFull = "COURSE_FULL";
    public const string InvalidStateTransition = "INVALID_STATE_TRANSITION";
    public const string CapacityServiceUnavailable = "CAPACITY_SERVICE_UNAVAILABLE";
}

public sealed record ApiProblemDetails(
    string Type,
    string Title,
    int Status,
    string Code,
    string Detail,
    string TraceId);

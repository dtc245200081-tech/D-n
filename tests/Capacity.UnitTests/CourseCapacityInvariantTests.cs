using CourseCapacity.Service.Domain;
using Xunit;

namespace Capacity.UnitTests;

public class CourseCapacityInvariantTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(10, -1)]
    [InlineData(10, 11)]
    public void Constructor_InvalidCapacityOrCount_Throws(int capacity, int registered)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Course(Guid.NewGuid(), "IT401", "Distributed Apps", capacity, registered));
    }

    [Fact]
    public void TryReserveSeat_StopsAtCapacity_AndIncrementsVersion()
    {
        var course = new Course(Guid.NewGuid(), "IT403", "Concurrency Lab", capacity: 10, registeredCount: 9, version: 9);

        Assert.True(course.TryReserveSeat());
        Assert.Equal(10, course.RegisteredCount);
        Assert.Equal(0, course.RemainingSeats);
        Assert.Equal(10, course.Version);

        Assert.False(course.TryReserveSeat());
        Assert.Equal(10, course.RegisteredCount);
        Assert.Equal(10, course.Version);
    }

    [Fact]
    public void TryReleaseSeat_NeverGoesNegative_AndIncrementsVersion()
    {
        var course = new Course(Guid.NewGuid(), "IT401", "Distributed Apps", capacity: 10, registeredCount: 1, version: 5);

        Assert.True(course.TryReleaseSeat());
        Assert.Equal(0, course.RegisteredCount);
        Assert.Equal(6, course.Version);

        Assert.False(course.TryReleaseSeat());
        Assert.Equal(0, course.RegisteredCount);
        Assert.Equal(6, course.Version);
    }

    [Fact]
    public void CourseReservation_TryRelease_IsIdempotent()
    {
        var now = DateTimeOffset.UtcNow;
        var reservation = new CourseReservation(Guid.NewGuid(), Guid.NewGuid(), now);

        Assert.True(reservation.TryRelease(now.AddSeconds(5)));
        Assert.Equal(ReservationStatus.Released, reservation.Status);
        Assert.False(reservation.TryRelease(now.AddSeconds(10)));
    }
}

using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-4990: review commands are admitted with their stage's declared memory.</summary>
public sealed class ReviewCommandMemoryBudgetTests
{
    private const long GiB = 1L << 30;

    [Fact]
    public async Task Declared_command_waits_until_its_reservation_fits_beside_running_commands()
    {
        var budget = new ReviewCommandMemoryBudget(20 * GiB);
        using var first = await budget.AcquireAsync(new ReviewStageMemoryDto(16 * GiB), default);

        var second = budget.AcquireAsync(new ReviewStageMemoryDto(8 * GiB), default);
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        Assert.Equal(16 * GiB, budget.ReservedBytes);

        first.Dispose();
        using var admitted = await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(8 * GiB, admitted.ChargedBytes);
        Assert.Equal(8 * GiB, budget.ReservedBytes);
        first.Dispose();
        Assert.Equal(8 * GiB, budget.ReservedBytes);
    }

    [Fact]
    public async Task Declaration_above_the_envelope_is_charged_as_the_whole_envelope()
    {
        var budget = new ReviewCommandMemoryBudget(8 * GiB);
        using var reservation = await budget.AcquireAsync(new ReviewStageMemoryDto(16 * GiB), default);

        Assert.Equal(8 * GiB, reservation.ChargedBytes);
        Assert.Equal(16 * GiB, reservation.DeclaredBytes);
        Assert.StartsWith("declared=16.0GiB reserved=8.0GiB capacity=8.0GiB", reservation.Describe(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Command_without_declaration_or_host_without_known_memory_keeps_the_host_envelope(bool declared)
    {
        var budget = new ReviewCommandMemoryBudget(declared ? null : 8 * GiB);

        using var reservation = await budget.AcquireAsync(declared ? new ReviewStageMemoryDto(16 * GiB) : null, default)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, reservation.ChargedBytes);
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Contains("admission=host-envelope", reservation.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelled_wait_reserves_nothing()
    {
        var budget = new ReviewCommandMemoryBudget(8 * GiB);
        using var held = await budget.AcquireAsync(new ReviewStageMemoryDto(8 * GiB), default);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => budget.AcquireAsync(new ReviewStageMemoryDto(GiB), cancel.Token));
        Assert.Equal(8 * GiB, budget.ReservedBytes);
    }
}

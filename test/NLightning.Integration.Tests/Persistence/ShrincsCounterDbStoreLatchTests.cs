using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace NLightning.Integration.Tests.Persistence;

using Domain.Crypto.Interfaces;
using Domain.Exceptions;
using Domain.Node.Options;
using Domain.Persistence.Interfaces;
using Infrastructure.Repositories.Database.Crypto;

/// <summary>
/// NL-1438 review (C3, C4): the restore latch of <see cref="ShrincsCounterDbStore"/> over a repository whose marks
/// the test completes by hand. Marks that run at once never reopen the store for each other.
/// </summary>
public sealed class ShrincsCounterDbStoreLatchTests
{
    private readonly Mock<IShrincsCounterDbRepository> _repository = new();
    private readonly Queue<TaskCompletionSource<int>> _marks = new();
    private readonly ShrincsCounterDbStore _store;
    private int _statefulKeys = 1;

    public ShrincsCounterDbStoreLatchTests()
    {
        _repository.Setup(r => r.CountStatefulKeysAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(() => _statefulKeys);
        _repository.Setup(r => r.MarkAllStatelessOnlyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                   .Returns(() =>
                    {
                        var mark = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                        lock (_marks)
                            _marks.Enqueue(mark);
                        return mark.Task;
                    });
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.SetupGet(u => u.ShrincsCounterDbRepository).Returns(_repository.Object);
        var services = new ServiceCollection();
        services.AddScoped(_ => unitOfWork.Object);
        var node = new NodeOptions();
        node.Features.AllowExperimentalFeatures = true;
        _store = new ShrincsCounterDbStore(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                                           Options.Create(new ShrincsOptions
                                           {
                                               CounterStore = ShrincsCounterStoreKind.Database
                                           }), Options.Create(node));
    }

    private bool IsOpen
    {
        get
        {
            try
            {
                _store.ThrowIfStatefulSigningStopped();
                return true;
            }
            catch (ShrincsStateException)
            {
                return false;
            }
        }
    }

    private async Task<TaskCompletionSource<int>> NextMarkAsync()
    {
        for (var i = 0; i < 2_000; i++)
        {
            lock (_marks)
            {
                if (_marks.TryDequeue(out var mark))
                    return mark;
            }

            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("No mark reached the repository");
    }

    [Fact]
    public async Task Given_TwoMarksAtOnce_When_TheLaterOneFailsAndTheEarlierCommits_Then_TheStoreStaysClosed()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        Assert.True(IsOpen);
        var first = _store.MarkAllStatelessOnlyAsync("restore: first", ct);
        var firstWrite = await NextMarkAsync();
        var second = _store.MarkAllStatelessOnlyAsync("restore: second", ct);
        var secondWrite = await NextMarkAsync();
        Assert.False(IsOpen);

        // Act: the later mark fails while the earlier one is still being written, then the earlier one commits
        secondWrite.SetException(new IOException("database"));
        await Assert.ThrowsAsync<IOException>(() => second);
        Assert.False(IsOpen);
        firstWrite.SetResult(1);
        await first;

        // Assert: the earlier commit does not cover the later detection
        Assert.False(IsOpen);
        var refusal = Assert.Throws<ShrincsStateException>(_store.ThrowIfStatefulSigningStopped);
        Assert.Contains("restore", refusal.Message);
        await Assert.ThrowsAsync<ShrincsStateException>(() => _store.ClaimAsync(new byte[48], 16, new byte[32], ct));
        _repository.Verify(r => r.ClaimAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(),
                                             It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()),
                           Times.Never);

        // A mark that starts after the failure and commits opens it again
        var third = _store.MarkAllStatelessOnlyAsync("restore: third", ct);
        (await NextMarkAsync()).SetResult(0);
        await third;
        Assert.True(IsOpen);
    }

    [Fact]
    public async Task Given_TwoMarksAtOnce_When_TheEarlierOneFailsAndTheLaterCommits_Then_TheStoreOpensOnlyAfterBoth()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var first = _store.MarkAllStatelessOnlyAsync("restore: first", ct);
        var firstWrite = await NextMarkAsync();
        var second = _store.MarkAllStatelessOnlyAsync("restore: second", ct);
        var secondWrite = await NextMarkAsync();

        // Act & Assert: closed while either is pending; the later commit covers the earlier failure
        firstWrite.SetException(new IOException("database"));
        await Assert.ThrowsAsync<IOException>(() => first);
        Assert.False(IsOpen);
        secondWrite.SetResult(1);
        await second;
        Assert.True(IsOpen);
    }

    [Fact]
    public async Task Given_NoStatefulKey_When_Marked_Then_NothingIsWrittenAndTheStoreStaysOpen()
    {
        // Arrange (C4)
        _statefulKeys = 0;

        // Act
        var marked = await _store.MarkAllStatelessOnlyAsync("restore: test", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, marked);
        Assert.True(IsOpen);
        _repository.Verify(r => r.MarkAllStatelessOnlyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
                           Times.Never);
    }

    [Fact]
    public async Task Given_AnEvidenceCheckThatFails_When_Claimed_Then_NothingIsHandedOutUntilItPasses()
    {
        // Arrange (C1): the check of the saved data-loss flags cannot read the database
        var ct = TestContext.Current.CancellationToken;
        _repository.Setup(r => r.HasUnresolvedDataLossAsync(It.IsAny<CancellationToken>()))
                   .ThrowsAsync(new IOException("database"));
        _repository.Setup(r => r.ClaimAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(),
                                            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(0UL);

        // Act & Assert: refused, and the repository's claim never ran; once the check passes, claims go through and
        // the check is not repeated
        await Assert.ThrowsAsync<IOException>(() => _store.ClaimAsync(new byte[48], 16, new byte[32], ct));
        _repository.Verify(r => r.ClaimAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(),
                                             It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()),
                           Times.Never);
        _repository.Setup(r => r.HasUnresolvedDataLossAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Assert.Equal(0UL, await _store.ClaimAsync(new byte[48], 16, new byte[32], ct));
        Assert.Equal(0UL, await _store.ClaimAsync(new byte[48], 16, new byte[32], ct));
        _repository.Verify(r => r.HasUnresolvedDataLossAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }
}
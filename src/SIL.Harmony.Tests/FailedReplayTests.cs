using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests;

/// <summary>When a change throws, the log and the exception have to say which one it was</summary>
public class FailedReplayTests : DataModelTestBase
{
    private const string UserText = "what a user wrote";
    private readonly LogRecorder _log;

    public FailedReplayTests() : this(new LogRecorder())
    {
    }

    private FailedReplayTests(LogRecorder log) : base(configure: services => services
        .AddLogging(logging => logging.AddProvider(log))
        .Configure<HarmonyConfig>(config => config.ModelVersionBuilder.Add(1, "Added a broken change", v => v.Change<BrokenChange>())))
    {
        _log = log;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamesTheChangeThatThrew(bool afterAnAwait)
    {
        var wordId = Guid.NewGuid();
        await WriteNextChange(SetWord(wordId, "word"));
        var commit = NewCommit(SetWord(Guid.NewGuid(), "fine"), new BrokenChange(wordId, UserText, afterAnAwait));

        var act = () => AddCommitsViaSync([commit]);

        var exception = (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which;
        exception.Message.Should().Be(BrokenChange.Message(UserText));
        exception.StackTrace.Should().Contain(nameof(BrokenChange));
        exception.Data["Harmony.CommitId"].Should().Be(commit.Id);
        exception.Data["Harmony.ChangeIndex"].Should().Be(1);
        exception.Data["Harmony.ChangeType"].Should().Be(nameof(BrokenChange));
        exception.Data["Harmony.EntityId"].Should().Be(wordId);
        var (message, logged) = _log.Errors.Should().ContainSingle().Which;
        message.Should().Contain(commit.Id.ToString()).And.Contain("index 1").And.Contain(nameof(BrokenChange))
            .And.Contain(wordId.ToString()).And.Contain(nameof(InvalidOperationException));
        message.Should().NotContain(UserText);
        logged.Should().BeNull("its message has the user's text");
    }

    [Fact]
    public async Task NamesAnEditOfAMissingEntity()
    {
        var change = new BrokenChange(Guid.NewGuid(), UserText, false);

        var act = async () => await WriteNextChange(change);

        var exception = (await act.Should().ThrowExactlyAsync<NotSupportedException>()).Which;
        exception.Data["Harmony.EntityId"].Should().Be(change.EntityId);
        _log.Errors.Should().ContainSingle();
    }

    [Fact]
    public async Task LogsNothingWhenNothingFails()
    {
        await WriteNextChange(SetWord(Guid.NewGuid(), "word"));

        _log.Errors.Should().BeEmpty();
    }

    private Commit NewCommit(params IChange[] changes)
    {
        var commit = new Commit { ClientId = Guid.NewGuid(), HybridDateTime = new HybridDateTime(NextDate(), 0) };
        commit.ChangeEntities.AddRange(changes.Select((change, index) => DataModel.ToChangeEntity(change, index, commit.Id, CrdtConfig)));
        return commit;
    }

    public class BrokenChange(Guid entityId, string text, bool afterAnAwait) : EditChange<Word>(entityId), IPolyType
    {
        public static string TypeName => nameof(BrokenChange);
        public string Text { get; } = text;
        public bool AfterAnAwait { get; } = afterAnAwait;

        public static string Message(string text) => $"Can't use '{text}'";

        public override async ValueTask ApplyChange(Word entity, IChangeContext context)
        {
            if (AfterAnAwait) await Task.Yield();
            throw new InvalidOperationException(Message(Text));
        }
    }

    private sealed class LogRecorder : ILoggerProvider, ILogger
    {
        public List<(string Message, Exception? Exception)> Errors { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Errors.Add((formatter(state, exception), exception));
        }

        public void Dispose()
        {
        }
    }
}

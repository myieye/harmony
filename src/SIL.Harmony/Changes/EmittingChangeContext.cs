namespace SIL.Harmony.Changes;

/// <summary>
/// A change context that takes dynamic changes. Every context Harmony passes to
/// <see cref="IChange.ApplyChange"/> and <see cref="IChange.NewEntity"/> is one. A test that applies a change against
/// its own <see cref="IChangeContext"/> implements this as well, to see what the change emits.
/// </summary>
public interface IEmittingChangeContext : IChangeContext
{
    /// <inheritdoc cref="EmittingChangeContextExtensions.Emit"/>
    void Emit(IChange change);

    /// <inheritdoc cref="EmittingChangeContextExtensions.AuthoredModelVersion"/>
    int AuthoredModelVersion { get; }

    /// <inheritdoc cref="EmittingChangeContextExtensions.IsDynamic"/>
    bool IsDynamic { get; }
}

public static class EmittingChangeContextExtensions
{
    /// <summary>
    /// Emits a dynamic change: a change to another entity that follows from the one applying now. Harmony applies it
    /// after the current change, behind anything emitted before it, and before the next change of the commit. Its
    /// result is stored under the same commit, as if the commit had contained it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dynamic change is never stored or synced. Every client derives it again whenever it replays the commit, so
    /// it must depend only on the emitting change and on what <paramref name="context"/> returns, never on the clock,
    /// a random value or anything outside the context. Its type needs no <c>$type</c> name and is not listed in a
    /// model version.
    /// </para>
    /// <para>
    /// It applies like an authored change, with one difference: an edit of an entity that never existed is skipped
    /// instead of throwing. It applies to a deleted entity, so check <see cref="IChangeContext.IsObjectDeleted"/>
    /// first when that matters.
    /// </para>
    /// <para>
    /// When it creates an entity, set <see cref="Config.HarmonyConfig.MissingEntityHandling"/> to
    /// <see cref="Config.MissingEntityHandling.Skip"/>: a commit that arrives late can make replay stop creating the
    /// entity, and an authored edit of it would otherwise fail the sync.
    /// </para>
    /// <para>
    /// A change that starts emitting, or emits something different, changes how history replays: list its type in a
    /// new model version, usually with <c>invalidateFrom: 0</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">the context is a test double that doesn't implement <see cref="IEmittingChangeContext"/></exception>
    public static void Emit(this IChangeContext context, IChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (context is not IEmittingChangeContext emittingContext)
        {
            throw new NotSupportedException(
                $"{context.GetType().Name} can't take an emitted change. Implement {nameof(IEmittingChangeContext)} on it to record what a change emits.");
        }

        emittingContext.Emit(change);
    }

    /// <summary>
    /// The model version of the app that authored the change applying now. For a dynamic change and a reaction, that of the
    /// authored change that started the cascade. It is stored and synced with the change, so every client gets the same.
    /// Use it to tell what its author can't have known, e.g. that a kind of change exists.
    /// </summary>
    /// <remarks>Commits from before model versions have 0, like those of the first version.</remarks>
    /// <exception cref="NotSupportedException">the context is a test double that doesn't implement <see cref="IEmittingChangeContext"/></exception>
    public static int AuthoredModelVersion(this IChangeContext context)
    {
        return context is IEmittingChangeContext emittingContext
            ? emittingContext.AuthoredModelVersion
            : throw new NotSupportedException(
                $"{context.GetType().Name} doesn't know the author's model version. Implement {nameof(IEmittingChangeContext)} on it.");
    }

    /// <summary>
    /// Whether the change applying now, or the one a reaction runs for, is a dynamic one: it was emitted, or removes a
    /// reference to a deleted object. A reaction that corrects a value uses it to tell what somebody wrote from its own corrections.
    /// </summary>
    /// <exception cref="NotSupportedException">the context is a test double that doesn't implement <see cref="IEmittingChangeContext"/></exception>
    public static bool IsDynamic(this IChangeContext context)
    {
        return context is IEmittingChangeContext emittingContext
            ? emittingContext.IsDynamic
            : throw new NotSupportedException(
                $"{context.GetType().Name} doesn't know whether the change is dynamic. Implement {nameof(IEmittingChangeContext)} on it.");
    }
}

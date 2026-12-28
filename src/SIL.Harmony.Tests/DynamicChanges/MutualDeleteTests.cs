using Microsoft.Extensions.Logging.Abstractions;
using SIL.Harmony.Changes;
using SIL.Harmony.Db;
using SIL.Harmony.Entities;
using SIL.Harmony.Tests.Mocks;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// What a deleted entity still references when the delete travels in a circle. The delete cascade had these results
/// before it was made of dynamic changes and databases hold them, so a rebuild has to give the same.
/// </summary>
public class MutualDeleteTests : CommitTestBase
{
    /// <summary>goes when an owner is deleted, and only forgets a deleted link</summary>
    private class Node : IObjectBase<Node>
    {
        public Guid Id { get; init; } = Guid.NewGuid();
        public DateTimeOffset? DeletedAt { get; set; }
        public Guid? Owner { get; set; }
        public Guid? Link { get; set; }

        public Guid[] GetReferences() => [.. new[] { Owner, Link }.OfType<Guid>()];

        public void RemoveReference(Guid id, CommitBase commit)
        {
            if (Owner == id) DeletedAt = commit.DateTime;
            if (Link == id) Link = null;
        }

        public IObjectBase Copy() => new Node { Id = Id, DeletedAt = DeletedAt, Owner = Owner, Link = Link };
    }

    private class ReviveChange(Guid entityId) : EditChange<Node>(entityId)
    {
        public override ValueTask ApplyChange(Node entity, IChangeContext context)
        {
            entity.DeletedAt = null;
            return ValueTask.CompletedTask;
        }
    }

    private class DeleteThenChange(Guid entityId, params IChange[] emitted) : EditChange<Node>(entityId)
    {
        public override ValueTask ApplyChange(Node entity, IChangeContext context)
        {
            entity.DeletedAt = context.Commit.DateTime;
            foreach (var change in emitted) context.Emit(change);
            return ValueTask.CompletedTask;
        }
    }

    private Task<Dictionary<Guid, Node>> Delete(Node deleted, params Node[] nodes) =>
        Apply(new DeleteChange<Node>(deleted.Id), nodes);

    private async Task<Dictionary<Guid, Node>> Apply(IChange change, params Node[] nodes)
    {
        var commit = NextCommit();
        var baseline = new FakeSnapshotView([.. nodes.Select(n => new ObjectSnapshot(n, commit, isRoot: true))]);
        var (snapshots, _) = await SnapshotWorker.ComputeNewSnapshotsAndCheckpoints(
            baseline, [NextCommit(change)], SampleConfig, NullLogger.Instance);
        return snapshots.Select(s => (Node)s.Entity.DbObject).ToDictionary(n => n.Id);
    }

    [Fact]
    public async Task AnEntityAChangeDeletedKeepsItsReferenceToWhatGoesWithIt()
    {
        var parent = new Node();
        var child = new Node { Owner = parent.Id };
        parent.Link = child.Id;

        var after = await Delete(parent, parent, child);

        after[parent.Id].DeletedAt.Should().NotBeNull();
        after[parent.Id].Link.Should().Be(child.Id);
        after[child.Id].DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task AnEntityThatGoesWithAnotherLosesItsReferenceToWhatGoesWithItself()
    {
        var top = new Node();
        var middle = new Node { Owner = top.Id };
        var bottom = new Node { Owner = middle.Id };
        middle.Link = bottom.Id;

        var after = await Delete(top, top, middle, bottom);

        after.Values.Should().HaveCount(3).And.OnlyContain(n => n.DeletedAt != null);
        after[middle.Id].Link.Should().BeNull();
    }

    [Fact]
    public async Task AReferenceToItselfStaysOnlyOnTheEntityAChangeDeleted()
    {
        var parent = new Node();
        parent.Link = parent.Id;
        var child = new Node { Owner = parent.Id };
        child.Link = child.Id;

        var after = await Delete(parent, parent, child);

        after[parent.Id].Link.Should().Be(parent.Id);
        after[child.Id].Link.Should().BeNull();
    }

    [Fact]
    public async Task AnEntityTheCascadeRevivesLosesItsReferenceToWhatIsDeletedAfterwards()
    {
        var target = new Node();
        var revived = new Node { Link = target.Id };

        var after = await Apply(
            new DeleteThenChange(revived.Id, new ReviveChange(revived.Id), new DeleteChange<Node>(target.Id)), revived, target);

        after[target.Id].DeletedAt.Should().NotBeNull();
        after[revived.Id].DeletedAt.Should().BeNull();
        after[revived.Id].Link.Should().BeNull();
    }
}

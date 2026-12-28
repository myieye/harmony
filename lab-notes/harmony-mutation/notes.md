# Mutation testing of the Harmony changes in the groundwork release: notes

Branch claude/lab-harmony-mutation (this folder, never merge). The tests are on claude/keep-unreadable-changes, with the same commits in the lexbox twin.
Covered: fork pull requests 13, 14, 15, 4 and 16, and the code around them.

## Method
Same as round two of lexbox: hand-planted mutants that a variable switches (`M.Is(id)`, MUT=id), one build, only the tests that reach each one.
- `muts.py` is the list, `plant.py ROOT` plants all, `build.sh` does that in a throwaway worktree. It also adds an attribute that writes, for a serial run with COVLOG, which mutants each test reaches.
- `run.py OUT CAP [ids]`: rarest tests first, those of the classes about the file before the others. `results.json` has every result, `show.py` lists the rest.
  Caught always means a named test that failed. No run timed out.
- `HistoryFuzzTests.cs`: random histories. Put it in SIL.Harmony.Tests (`buildfuzz.sh`; without planted mutants it needs a class M with a static int Current), run it with `fuzz.sh TREE OUT FIRST SEEDS [mutants]`.
  JOB runs the same histories with each mutant, in one process: 25 histories, about 70 s for a mutant that makes no difference, mostly under 15 s otherwise.

## What a random history is
70 commits of three clients with ties in time, counters up to 11 and parts of a millisecond, some empty; or three devices that write and sync themselves over JSON.
Words, definitions, examples, tags: created, edited, moved, linked, deleted, revived, half of the histories mostly cascades. Version 0 doesn't know tags, can't read some texts and applies one type in an old way.
They arrive in random order and portions, some twice. In between: rebuilds with 1 to 40 changes a batch, updates, downgrades, and a kill at a random save of a sync, a rebuild or an update, after which nothing may have changed.
After about a third of the steps, compared with a plain replay in memory: every snapshot, every checkpoint, the first and last snapshot of each entity, every projected row, what an interceptor was told, two random reads at a commit, and FindSkippedChange.

## Result: no fault in the code
700 random histories of the last version (seeds 2000 to 2349 and 3000 to 3349) had no difference: 7,310 comparisons, 1,526 rebuilds, 718 updates and downgrades, 1,141 kills, and 2,306 comparisons with something skipped.
Some rare things are rare here too: only about 1 in 100 histories needs a row that a late commit brings back (mutant 2012, what pull request 4 fixes).
`RandomVersionsTests` of lab-notes/unreadable-changes (a server, a sync folder, three versions): 180 new histories, all right.
At least 395 histories of the first version ran too. Three failures were the generator's own (seeds 1295, 1378, 1395 of its first version): an edit at the same time as the first commit but before it, which no app can write.

| | |
|---|---|
| Planted | 311 |
| Caught by the tests that were there | 244 |
| Caught by a new test, each shown to fail with the mutant | 31 |
| Left, looked at one by one | 36 |

## Gaps closed
| Planted mistake | What it would do | Test |
|---|---|---|
| 10006, 10007: only the first, or only the last new version is asked whether it is major | an app that skips a version doesn't rebuild: with version 3 that is the whole repair | AnyMajorVersionAmongTheNewOnesRegeneratesAllSnapshots |
| 1006, 1045: the last skipped change counts, not the first; 3048: a skipped change that arrives later but is older isn't remembered | after the update a change is missing for good, and the model is called complete | TheFirstSkippedChangeIsRemembered |
| 10013: the replay after an update starts at the skipped change, though a listed one is older | the listed one keeps its old effect | TheReplayAfterTheUpdateStartsAtTheOldestOfSkippedAndListedChanges |
| 10019, 3042, 3046: the wrong oldest change to replay from | the same | ModelVersionsToInvalidateStartAtTheInvalidatedVersion, FindOldestCommitLooksAtTheCounterToo |
| 12010: snapshots that were never brought up to date are called complete; 12014, 12015: skipped changes looked for from the wrong state | FwHeadless would sync an incomplete model, or refuse a complete one | AModelOfAnotherVersionIsNeverCalledComplete, NothingIsSkippedWhenEverythingCouldBeApplied, AChangeThatCantBeAppliedIsFound |
| 3053: a batch ends without looking at the counter | a rebuild fails, or applies changes in another order | BatchedRebuildTests has counters now |
| 5010, 5013, 5015: counters as text, and ids and counters at the edge of a view | a replay from a checkpoint starts from another state than a rebuild | AView_HasWhatIsBeforeItsCommitInCommitOrder |
| 5003: reads at a commit ignore what the checkpoint has | wrong history | GetSnapshotsAtCommit_BetweenCheckpoints_BuildsOnTheCheckpoint |
| 12004, 17003: the clock isn't set forward by a sync, or without its counter | an edit of what a faster clock wrote seems to do nothing | TheLastEditWins_ThoughTheClockOfWhatWasSyncedIsAhead, TakeLatestTime_ComparesTheCounterOfEqualTimes |
| 1001, 1013, 1014, 1015, 1047 | changes of a commit in the wrong order; an entity turned into another type; a change of a base type left out | SnapshotWorkerTests |
| 13007, 15003 | everything is sent at each sync; SyncMany hides errors | SyncableTests, SyncRecoveryTests |
| 21009, 29001, 12024, 21007, 24002 | a handler doesn't hear of a rebuild; the log names the wrong change; reads at an exact time; deleted entities | BatchedRebuildTests, UnreadableChangeTests, ModelSnapshotTests, ModelAtCommitTests |

## Left without a test
- Only slower or more memory, same result: 2001, 2005, 2019, 2025, 3005, 3033, 5004, 5007, 5008, 10002, 12013, 12019, 12020, 12021, 12022, 13002.
- Same result, by reading and in the random histories: 1024 (one more snapshot that is equal), 2004, 2015, 4002, 7008, 12007, 12017, 21001, 21002 (SQLite happens to take the right one), 21013, 22003, 26001, 26005.
- Not reachable: 2016 (what a late commit takes back can't have been deleted at the checkpoint and still not be written again), 12023 (a commit that an app writes always has a new id).
- 1016, 1021, 1026: only the deletion time of what is already deleted changes. All clients need the same rule, but nobody sees a difference.
- 3012 (a table whose name differs only in capitals), 26007 (two syncs into one folder at the same time in one process).

## Not covered
- Real process kills: a kill here is an exception at a save. SQLite's own rollback and VACUUM after the first download aren't tested by it.
- PostgreSQL, linq2db, ResourceService, most of JsonSyncable, the performance tests.
- An entity that a late commit keeps from ever being created keeps its row (known, see RestoredSnapshots). No random history has that.
- Unique values that edits swap between rows (pull request 8), several commits of one client in one millisecond (another branch): left out of the histories.
- Of the mutants from 12019 on, only 12019 and 13002 ran in the random histories, the others only against the tests. A mutant that made no difference had just 25 histories.

## Checks at the end
Harmony f2320eb (tests only, no product code changed): 633 passed, 3 skipped as before, without the performance tests, and the format check. Lexbox twin a0e221f21, identical: Fork Harmony 52224366442 green, performance tests included.

namespace AutoOrg.Verify;

public static class ActorTemporalSources
{
    public const string ReminderModel = """
        org ReminderOwner version "1.0"
        msg Arm(id: Id)
        msg Disarm(id: Id)
        msg Woke(id: Id)
        actor Desk[id: Id] {
          state { ticks = 0 }
          on a: Arm from Client { reminder wake after 1h }
          on c: Disarm from Client { cancel reminder wake }
          on reminder wake {
            ticks = ticks + 1
            emit Woke(id) -> External
          }
        }
        """;

    public const string StashModel = """
        org StashRecovery version "1.0"
        msg Work(id: Id)
        msg Open(id: Id)
        actor Desk[id: Id] {
          state { ready = false hits = 0 }
          on w: Work from Client {
            stash_until ready
            hits = hits + 1
          }
          on o: Open from Client { ready = true }
        }
        """;
}

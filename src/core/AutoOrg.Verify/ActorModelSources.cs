namespace AutoOrg.Verify;

public static class ActorModelSources
{
    public const string OrderedModel = """
        org OrderedWrites version "1.0"
        msg Changed(id: Id, label: Str)
        irreversible tool Log { write(label: Str) -> Str }
        actor Desk[id: Id] {
          state { last = "" }
          on c: Changed from Client {
            last = c.label
            call Log.write(c.label)
          }
        }
        """;

    public const string BeforeModel = """
        org VersionTest version "1.0.0"
        msg Init(id: Id)
        msg Work(id: Id)
        readonly tool SlowApi { inspect(tag: Str) -> Str }
        reentrant actor Desk[id: Id] {
          state { amount = 0 }
          on a: Init from Client { amount = 7 }
          on w: Work from Client {
            let result = call SlowApi.inspect("slow")
            amount = 12
          }
        }
        """;

    public const string AfterModel = """
        org VersionTest version "2.0.0"
        msg Init(id: Id)
        msg Work(id: Id)
        readonly tool SlowApi { inspect(tag: Str) -> Str }
        reentrant actor Desk[id: Id] {
          state { total = 0 }
          on a: Init from Client { total = 7 }
          on w: Work from Client {
            let result = call SlowApi.inspect("slow")
            total = 12
          }
        }
        migrate from "1.0.0" { actor Desk { map amount -> total } }
        """;
}

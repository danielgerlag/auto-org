using AutoOrg.Core;
using AutoOrg.Runtime;
using SamplePlugin;

static IMemoryStoreBackend OpenHost()
{
    var providers = new RuntimeProviders();
    new Plugin().Register(providers);
    if (!providers.Exports.SequenceEqual(["memory:sample_kv"]))
        throw new InvalidOperationException("Expected exactly the declared exports.");

    IMemoryStoreBackend Open(string? path) => MemoryBackendFactory.Create(
        "board", MemoryKind.Kv, new MemoryBindingEntry("sample_kv", path), ".", null, providers);
    try
    {
        Open("unsupported");
        throw new InvalidOperationException("Invalid configuration was accepted.");
    }
    catch (OrgBindingsValidationException) { }
    return Open(null);
}

var first = OpenHost();
first.WriteOrAppend("key", "message", "author");
if (first.ReadAll().Count != 1 || OpenHost().ReadAll().Count != 0)
    throw new InvalidOperationException("Expected two independent stores.");
Console.WriteLine("Registration, validation and host isolation passed.");

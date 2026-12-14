using System.Runtime.CompilerServices;
using AutoOrg.Runtime.Bedrock;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.GitHubCopilot;
using AutoOrg.Runtime.OpenRouter;

namespace AutoOrg.Tests;

internal static class ModelDriverRegistration
{
    [ModuleInitializer]
    internal static void Register()
    {
        FoundryModelDriver.Register();
        BedrockModelDriver.Register();
        OpenRouterModelDriver.Register();
        GitHubCopilotModelDriver.Register();
    }
}

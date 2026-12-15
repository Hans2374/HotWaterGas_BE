namespace HotWaterGas_BE.Tests;

/// <summary>
/// Entry point for the offline test runner.
/// </summary>
/// <remarks>
/// <para>
/// Run it with:
/// </para>
/// <code>
/// dotnet run --project HotWaterGas_BE.Tests
/// </code>
/// <para>
/// The process exits with 0 when every test passes and 1 otherwise, so
/// it can be used as a build gate. See <c>README.md</c> in this folder
/// for the full command list and the known limitations.
/// </para>
/// </remarks>
public static class Program
{
    public static async Task<int> Main()
    {
        Console.WriteLine("HotWaterGas backend — offline test suite");
        Console.WriteLine("No network, no database, no external service is contacted.");

        OptionsTests.Register();
        AiServiceOptionsTests.Register();
        DtoContractTests.Register();
        ServiceTests.Register();
        ControllerTests.Register();
        DecouplingTests.Register();
        ControllerDecouplingTests.Register();
        SteamSearchTests.Register();
        JwtChallengeTests.Register();
        AiGenerationJobPersistenceTests.Register();
        AiGenerationJobOptionsTests.Register();
        AiFailureClassificationTests.Register();
        JobDtoContractTests.Register();
        AiGenerationJobRoutingTests.Register();
        AiGenerationJobEmptyBodyCompatibilityTests.Register();
        AiGenerationJobRetryIdentityTests.Register();
        AiGenerationWorkerLifecycleTests.Register();
        AiGenerationWorkerDrainTests.Register();
        AiGenerationHubTests.Register();
        AiGenerationNotificationTests.Register();
        AiGenerationJobCleanupTests.Register();
        JobStateMachineTests.Register();
        AiGenerationWorkerCancellationTests.Register();
        AiDraftProductNameTests.Register();
        AiGenerationJobSchemaCheckTests.Register();
        HealthCheckEndpointTests.Register();
        DeveloperPublisherMultiValueTests.Register();

        return await TestRunner.RunAsync();
    }
}

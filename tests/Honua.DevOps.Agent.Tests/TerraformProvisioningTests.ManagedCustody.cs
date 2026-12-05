using System.Text.Json;
using Honua.DevOps.Agent.Operations;

namespace Honua.DevOps.Agent.Tests;

public sealed partial class TerraformProvisioningTests
{
    [Fact]
    public async Task Plan_ManagedCustodyMissing_RefusesBeforeStartingTerraform()
    {
        using TerraformTestRoot root = new();
        File.Delete(Path.Combine(root.AwsRoot, AwsManagedKeyCustody.ConfigurationFileName));
        FakeSubstrateRunner runner = new();
        using BackendGateway gateway = ProvisioningSubstrateFixtures.CreateGateway();
        OperationResponse response = await CreateCustodyToolkit(root, runner, gateway)
            .ProvisionInfrastructureAsync("aws-ecs", "small", "plan", "{}", false, "");

        Assert.Equal("variables-invalid", response.Status);
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("alias")]
    [InlineData("shared")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    public async Task Plan_ExplicitInvalidManagedCustody_RefusesEvenWithHostConfiguration(string invalid)
    {
        using TerraformTestRoot root = new();
        FakeSubstrateRunner runner = new();
        using BackendGateway gateway = ProvisioningSubstrateFixtures.CreateGateway();

        string keyRing = ProvisioningSubstrateFixtures.KeyRingWrappingKeyArn;
        string connection = ProvisioningSubstrateFixtures.ConnectionWrappingKeyArn;
        string fields = invalid switch
        {
            "alias" => $""" "connection_key_arn":"arn:aws:kms:us-east-1:123456789012:alias/honua" """,
            "shared" => $""" "connection_key_arn":"{keyRing}" """,
            "unknown" => $""" "connection_key_arn":"{connection}","provider":"aws-kms" """,
            "duplicate" => $""" "connection_key_arn":"{connection}","connection_key_arn":"{connection}" """,
            _ => throw new ArgumentOutOfRangeException(nameof(invalid))
        };
        string variables = """{"managed_key_custody":{"key_ring_key_arn":""" +
            JsonSerializer.Serialize(keyRing) + "," + fields + "}}";

        OperationResponse response = await CreateCustodyToolkit(root, runner, gateway)
            .ProvisionInfrastructureAsync("aws-ecs", "small", "plan", variables, false, "");

        Assert.Equal("variables-invalid", response.Status);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Plan_ExplicitManagedCustody_BindsExactValuesInTerraformVariables()
    {
        using TerraformTestRoot root = new();
        File.Delete(Path.Combine(root.AwsRoot, AwsManagedKeyCustody.ConfigurationFileName));
        FakeSubstrateRunner runner = new();
        using BackendGateway gateway = ProvisioningSubstrateFixtures.CreateGateway();
        string variables = "{\"managed_key_custody\":" + ProvisioningSubstrateFixtures.ManagedKeyCustodyInput + "}";

        OperationResponse response = await CreateCustodyToolkit(root, runner, gateway)
            .ProvisionInfrastructureAsync("aws-ecs", "small", "plan", variables, false, "");

        Assert.Equal("terraform-plan-ready", response.Status);
        ProcessCall plan = Assert.Single(runner.Calls, call => call.Operation == "terraform-exact-plan.sh");
        using JsonDocument varFile = JsonDocument.Parse(File.ReadAllText(plan.Option("--var-file")!));
        Assert.Equal(
            new AwsManagedKeyCustody(ProvisioningSubstrateFixtures.KeyRingWrappingKeyArn,
                ProvisioningSubstrateFixtures.ConnectionWrappingKeyArn),
            AwsManagedKeyCustody.ReadInput(varFile.RootElement.GetProperty(AwsManagedKeyCustody.InputName)));
        DeleteSavedPlanFrom(plan);
    }

    [Fact]
    public async Task Apply_ManagedCustodyChangedAfterPlan_RefusesToApply()
    {
        using TerraformTestRoot root = new();
        FakeSubstrateRunner runner = new();
        using BackendGateway gateway = ProvisioningSubstrateFixtures.CreateGateway();
        OperationResponse plan = await CreateCustodyToolkit(root, runner, gateway)
            .ProvisionInfrastructureAsync("aws-ecs", "small", "plan", "{}", false, "");
        Assert.Equal("terraform-plan-ready", plan.Status);
        File.WriteAllText(Path.Combine(root.AwsRoot, AwsManagedKeyCustody.ConfigurationFileName),
            JsonSerializer.Serialize(new AwsManagedKeyCustody(
                ProvisioningSubstrateFixtures.KeyRingWrappingKeyArn, ProvisioningSubstrateFixtures.OtherApprovalKeyArn)));

        OperationResponse response = await CreateCustodyToolkit(root, runner, gateway)
            .ProvisionInfrastructureAsync("aws-ecs", "small", "apply", "{}", true, plan.ConfirmationChallenge!,
                ProvisioningSubstrateFixtures.CreateApprovalReceipt(plan, "apply"));

        Assert.Equal("idempotency-conflict", response.Status);
        Assert.Equal(0, runner.ApplyCalls);
        DeleteSavedPlanFrom(Assert.Single(runner.Calls, call => call.Operation == "terraform-exact-plan.sh"));
    }

    [Fact]
    public async Task Apply_ManagedCustodyOutputChanged_RefusesToRecordProvisioningState()
    {
        using TerraformTestRoot root = new();
        FakeSubstrateRunner runner = new()
        {
            TerraformOutputJson = ProvisioningSubstrateFixtures.WithManagedKeyCustody(
                ProvisioningSubstrateFixtures.TerraformOutputJson, ProvisioningSubstrateFixtures.OtherApprovalKeyArn)
        };
        using BackendGateway gateway = ProvisioningSubstrateFixtures.CreateGateway();
        OperationResponse plan = await CreateCustodyToolkit(root, runner, gateway)
            .ProvisionInfrastructureAsync("aws-ecs", "small", "plan", "{}", false, "");
        Assert.Equal("terraform-plan-ready", plan.Status);

        OperationResponse response = await CreateCustodyToolkit(root, runner, gateway)
            .ProvisionInfrastructureAsync("aws-ecs", "small", "apply", "{}", true, plan.ConfirmationChallenge!,
                ProvisioningSubstrateFixtures.CreateApprovalReceipt(plan, "apply"));

        Assert.Equal("operator-contract-custody-mismatch", response.Status);
        Assert.Null(response.ProvisioningLineage);
        Assert.Equal(1, runner.ApplyCalls);
    }

    private static HonuaOperationsToolkit CreateCustodyToolkit(TerraformTestRoot root, FakeSubstrateRunner runner, BackendGateway gateway)
        => new(ProvisioningSubstrateFixtures.CreateRuntime(root.Path, ExecutionMode.Execute, ExecutionTier.ExecuteLowerEnv),
            gateway, ProvisioningSubstrateFixtures.DirectAllowedPolicy(), provisioningProcessRunner: runner);
}

using System.Text.Json;
using Honua.DevOps.Agent.Operations;

namespace Honua.DevOps.Agent.Tests;

public sealed partial class TerraformProvisioningTests
{
    private const string LambdaPlanInputs = """{"region":"us-west-2","honua_image_uri":"registry.example/honua@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""";

    private static OperationRuntime LambdaRuntime(string root) => ProvisioningSubstrateFixtures.CreateRuntime(root, ExecutionMode.Plan, ExecutionTier.Plan) with
    {
        RuntimeKind = "aws-lambda", RuntimeBackend = "honua-gitops-aws-lambda", ServerTargetId = "local",
        DeployTargetId = "honua-dev-dev-honua-live", TerraformDeploymentTargets = ["lambda"]
    };

    [Theory]
    [InlineData("")]
    [InlineData(""","redis_enabled":false""")]
    public async Task LambdaPlanUsesSameExactPlanWrapperAndPostgreSqlOnlyRoot(string redisSetting)
    {
        using var root = new TerraformTestRoot(rootName: "aws-serverless");
        var runner = new FakeSubstrateRunner();
        using var gateway = ProvisioningSubstrateFixtures.CreateGateway();
        var toolkit = new HonuaOperationsToolkit(LambdaRuntime(root.Path), gateway, provisioningProcessRunner: runner);
        string variables = LambdaPlanInputs[..^1] + redisSetting + "}";
        var response = await toolkit.ProvisionInfrastructureAsync("aws-lambda", "small", "plan", variables, confirmed: false, confirmation: "");
        Assert.Equal("terraform-plan-ready", response.Status);
        var plan = Assert.Single(runner.Calls, call => call.Operation == "terraform-exact-plan.sh");
        Assert.Equal(root.AwsRoot, plan.Option("--root"));
        Assert.Equal("honua-dev-dev-honua-live", plan.Option("--target-id"));
        using var inputs = JsonDocument.Parse(File.ReadAllText(plan.Option("--var-file")!));
        Assert.False(inputs.RootElement.GetProperty("redis_enabled").GetBoolean());
        Assert.DoesNotContain(runner.Calls, call => call.Operation is "init" or "plan" or "apply");
    }

    [Fact]
    public async Task LambdaPlanRefusesRedisBeforeRunningTerraform()
    {
        using var root = new TerraformTestRoot(rootName: "aws-serverless");
        var runner = new FakeSubstrateRunner();
        using var gateway = ProvisioningSubstrateFixtures.CreateGateway();
        var toolkit = new HonuaOperationsToolkit(LambdaRuntime(root.Path), gateway, provisioningProcessRunner: runner);
        string variables = LambdaPlanInputs[..^1] + ""","redis_enabled":true}""";
        var result = await toolkit.ProvisionInfrastructureAsync("aws-lambda", "small", "plan", variables, confirmed: false, confirmation: "");
        Assert.Equal("variables-invalid", result.Status);
        Assert.Contains("redis_enabled", result.Summary, StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("{\"region\":\"us-west-2\",\"honua_image_uri\":\"registry.example/honua:latest\"}")]
    [InlineData("{\"region\":\"us-west-2\",\"honua_image_uri\":\"registry.example/honua:v1\"}")]
    [InlineData("{\"region\":\"us-west-2\",\"honua_admin_password\":\"secret-must-not-pass\"}")]
    [InlineData("{\"region\":\"us-west-2\",\"region\":\"us-east-1\"}")]
    public async Task LambdaUnreviewableVariablesNeverReachProvider(string variables)
    {
        using var root = new TerraformTestRoot(rootName: "aws-serverless");
        var runner = new FakeSubstrateRunner();
        using var gateway = ProvisioningSubstrateFixtures.CreateGateway();
        var toolkit = new HonuaOperationsToolkit(LambdaRuntime(root.Path), gateway, provisioningProcessRunner: runner);
        var result = await toolkit.ProvisionInfrastructureAsync("aws-lambda", "small", "plan", variables, confirmed: false, confirmation: "");
        Assert.NotEqual("terraform-plan-ready", result.Status);
        Assert.Empty(runner.Calls);
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Honua.DevOps.Agent.Operations;

internal sealed record AwsManagedKeyCustody(
    [property: JsonPropertyName("key_ring_key_arn")] string KeyRingKeyArn,
    [property: JsonPropertyName("connection_key_arn")] string ConnectionKeyArn)
{
    internal const string InputName = "managed_key_custody";
    internal const string OutputName = "key_custody";
    internal const string ConfigurationFileName = "honua-managed-key-custody.json";

    private const int MaxConfigurationBytes = 65_536;

    private static readonly Regex KeyArn = new(
        @"\Aarn:aws[a-z-]*:kms:[a-z0-9-]+:[0-9]{12}:key/(?:[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}|mrk-[0-9a-fA-F]{32})\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static AwsManagedKeyCustody ReadInput(JsonElement input) => Read(input, CustodyForm.Input) ?? throw InvalidInput();

    internal static AwsManagedKeyCustody? BindInput(string terraformRoot, Dictionary<string, object?> variables, string action)
    {
        if (variables.TryGetValue(InputName, out object? supplied))
            return (AwsManagedKeyCustody)supplied!;

        string path = Path.Combine(terraformRoot, ConfigurationFileName);
        // Historical Terraform roots can still be used for reviewed teardown.
        if (action == "destroy" && !File.Exists(path) && !File.Exists(Path.Combine(terraformRoot, "managed-key-custody.tf")))
            return null;

        try
        {
            using FileStream file = File.OpenRead(path);
            var buffer = new byte[MaxConfigurationBytes + 1];
            int length = file.ReadAtLeast(buffer, buffer.Length, throwIfEndOfStream: false);
            if (length > MaxConfigurationBytes) throw InvalidInput();
            using JsonDocument document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 16 });
            AwsManagedKeyCustody custody = ReadInput(document.RootElement);
            variables[InputName] = custody;
            return custody;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            throw InvalidInput();
        }
    }

    internal static (bool Valid, AwsManagedKeyCustody? Custody) ReadProjection(JsonElement source)
    {
        AwsManagedKeyCustody? custody = null;
        foreach (JsonProperty property in source.EnumerateObject())
        {
            if (property.Name != OutputName) continue;
            if (custody is not null) return (false, null);
            custody = Read(property.Value, CustodyForm.Projection);
            if (custody is null) return (false, null);
        }
        return (true, custody);
    }

    private static AwsManagedKeyCustody? Read(JsonElement input, CustodyForm form)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;

        string? keyRing = null;
        string? connection = null;
        bool provider = false;
        foreach (JsonProperty property in input.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String) return null;
            string value = property.Value.GetString()!;
            switch (property.Name)
            {
                case "key_ring_key_arn" when keyRing is null && KeyArn.IsMatch(value):
                    keyRing = value;
                    break;
                case "connection_key_arn" when connection is null && KeyArn.IsMatch(value):
                    connection = value;
                    break;
                case "provider" when form == CustodyForm.Projection && !provider && value == "aws-kms":
                    provider = true;
                    break;
                default:
                    return null;
            }
        }

        if (keyRing is null || connection is null || (form == CustodyForm.Projection && !provider) ||
            string.Equals(keyRing, connection, StringComparison.OrdinalIgnoreCase))
            return null;
        return new AwsManagedKeyCustody(keyRing, connection);
    }

    private static InvalidOperationException InvalidInput() => new(
        "Fresh AWS provisioning requires managed_key_custody with distinct exact KMS key ARNs in key_ring_key_arn and connection_key_arn. Supply it in variablesJson or honua-managed-key-custody.json.");

    private enum CustodyForm { Input, Projection }
}

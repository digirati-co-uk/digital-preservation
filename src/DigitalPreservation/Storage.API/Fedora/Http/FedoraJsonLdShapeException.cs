using System.Text.Json.Nodes;

namespace Storage.API.Fedora.Http;

/// <summary>
/// Fedora's JSON-LD couldn't be read into the shape the response models expect (#452, #545). The
/// message names what was missing and the keys that were there.
/// </summary>
public class FedoraJsonLdShapeException : Exception
{
    public FedoraJsonLdShapeException(string message) : base(message)
    {
    }

    public FedoraJsonLdShapeException(string message, JsonObject root)
        : base(message + " Keys seen: " + string.Join(", ", root.Select(p => p.Key)) + ".")
    {
    }
}

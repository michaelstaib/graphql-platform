using Microsoft.Extensions.Primitives;

namespace HotChocolate.Fusion.Transport.Http;

/// <summary>
/// A dictionary that calls <paramref name="onLookup"/> before each lookup.
/// </summary>
internal sealed class CallbackDictionary(Action onLookup)
    : Dictionary<string, StringValues>, IDictionary<string, StringValues>
{
    bool IDictionary<string, StringValues>.TryGetValue(string key, out StringValues value)
    {
        onLookup();
        return TryGetValue(key, out value);
    }
}

using System.ComponentModel;

namespace Ryoiki;

/// <summary>What says that two requests are the same one. Used by generated code.</summary>
/// <param name="Key">Chosen by the client.</param>
/// <param name="Fingerprint">A hash of the whole request, because a client can use a key twice by mistake.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record IdempotencyKey(string Key, string Fingerprint);

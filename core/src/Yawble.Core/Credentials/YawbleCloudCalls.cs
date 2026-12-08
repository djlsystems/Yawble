namespace Yawble.Core.Credentials;

/// <summary>
/// What the run's gateway tells Yawble Agent's model source about its calls to the Yawble Cloud model proxy: the sign-in
/// was refused (drop it), the cloud refused a call for a reason the person must fix (credit, cap, plan), or a call went
/// through. The model source that holds the Yawble Cloud sign-in implements it; the gateway reaches it through
/// <see cref="Gateway.IGatewayCredentials"/>. No method is given the token.
/// </summary>
public interface IYawbleCloudCalls
{
    /// <summary>The proxy answered 401 (signed_out): the stored Yawble Cloud sign-in no longer works.</summary>
    void CloudSignedOut();

    /// <summary>The proxy refused a call with <paramref name="code"/> (its error code); <paramref name="sentence"/> is what the run shows.</summary>
    void NoteCloudRefusal(string code, string sentence);

    /// <summary>A call through the proxy was answered 2xx.</summary>
    void CloudCallOk();
}

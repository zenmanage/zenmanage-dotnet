namespace Zenmanage;

/// <summary>
/// Where the application runs, which decides the keys the SDK takes.
/// </summary>
public enum RuntimeEnvironment
{
    /// <summary>
    /// On a server you control. Takes only server keys (<c>srv_</c>).
    /// </summary>
    Server,

    /// <summary>
    /// On a user's device, such as a Blazor WebAssembly, .NET MAUI or desktop app. Takes client keys (<c>cli_</c>)
    /// and mobile keys (<c>mob_</c>), and refuses a server key, because anyone who has the app can extract it.
    /// </summary>
    Client
}

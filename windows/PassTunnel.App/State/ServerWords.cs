namespace PassTunnel.App.State;

public enum ServerWordsKind { Banner, Notice, Error }

/// What a server says to the user while they sign in. Anything can be in it, so it is only shown as the server's own words, as plain text.
public sealed record ServerWords(ServerWordsKind Kind, string Text)
{
    public bool IsError => Kind == ServerWordsKind.Error;
}

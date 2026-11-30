namespace DesktopAmbient;

// Layout.cs references this DTO; the actual Windows capture backend is outside this wire test.
public sealed record WindowSourceIdentity(string Executable, string WindowClass, string Title);

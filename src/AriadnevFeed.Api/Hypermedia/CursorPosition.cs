using System.Runtime.InteropServices;

namespace AriadnevFeed.Api.Hypermedia;

[StructLayout(LayoutKind.Auto)]
public readonly record struct CursorPosition(DateTimeOffset Timestamp, Guid Id);

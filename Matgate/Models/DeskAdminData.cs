using Mat.Desk.Server;

namespace Matgate.Models;

// What Administration -> Remote maintenance shows: the settings and the last sessions (newest first).
public sealed record DeskAdminData(DeskSettings Settings, IReadOnlyList<DeskLogEntry> Recent);

using Mat.Desk.Server;

namespace Matgate.Models;

// What Administration -> Remote maintenance shows: the settings, the sessions that run right now (with their mode: watching or controlling) and the last sessions (newest first).
public sealed record DeskAdminData(DeskSettings Settings, IReadOnlyList<DeskLogEntry> Recent, IReadOnlyList<DeskActiveSession> Active);

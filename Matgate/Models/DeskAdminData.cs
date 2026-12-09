using Mat.Desk.Server;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Models;

// What Administration -> Remote maintenance shows: the settings, the sessions that run right now (with their mode: watching or controlling), the devices that can be reached without asking
// (step 11: with where they came from and who set them up) and the last sessions (newest first).
public sealed record DeskAdminData(DeskSettings Settings, IReadOnlyList<DeskLogEntry> Recent, IReadOnlyList<DeskActiveSession> Active, IReadOnlyList<DeviceEntry> Devices);

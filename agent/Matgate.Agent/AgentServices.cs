namespace Matgate.Agent;

// What the agent's common part asks of the system it runs on. Everything that talks to Matgate - the
// connection, files, terminals, the logo - is the same on Windows, Linux and macOS; what differs is how a
// program gets a terminal, how the screen is shown (IAgentScreen, in Mat.Agent), and how the agent replaces
// itself with a new version.

// A program in a pseudo console, wherever it runs.
public interface IPty
{
    event Action<byte[], int>? Output;

    event Action<int>? Exited;

    void Write(ReadOnlySpan<byte> data);

    void Resize(int columns, int rows);

    void Kill();
}

// Starts programs in terminals: ConPTY on Windows (in this process, or in the session of whoever is signed
// in), a pseudo terminal on Linux and macOS.
public interface IPtyStarter
{
    IPty Start(string id, string command, string? directory, int columns, int rows);
}

// A new version, brought by Matgate over the connection it already has.
public interface IAgentUpdates
{
    bool CanUpdate { get; }

    AgentFrame Begin(AgentFrame request);

    AgentFrame Write(AgentFrame request);

    AgentFrame Apply(AgentFrame request, Action shutdown);
}

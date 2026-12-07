namespace Matgate.Agent;

// The part of the configuration every program on Mat.Agent has: who it is, where it connects to and whether (and how) it shares
// the screen. The Matgate agent's own settings - port, certificate, files, terminals, tunnel - are in AgentConfig, which continues
// this class; it is one file with one set of keys.
public class AgentCoreConfig
{
    // Matgate's "connection password" for this agent. Generated on the first start.
    public string Token { get; set; } = "";

    // Shown in Matgate when set; otherwise the machine name.
    public string Name { get; set; } = "";

    // The screen (desktop with mouse, keyboard, sound and clipboard) in Matgate. Works when the agent runs as
    // the signed-in user, or as a LocalSystem service (then also at the sign-in screen); a service under any
    // other account sees no desktop.
    public bool Screen { get; set; } = true;

    // Where the microphone of the person in the browser is played (see Screen/Microphone.cs). Empty: into a
    // virtual audio cable, if the machine has one - its other end is a microphone programs can pick. A part
    // of a playback device's name: into that device. "speakers": on the machine's loudspeakers. "off": nowhere.
    public string Microphone { get; set; } = "";

    // Game controllers of the browser as Xbox controllers of this machine. Needs the ViGEmBus driver.
    public bool Gamepads { get; set; } = true;

    // Matgate's address ("https://matgate.example.com"). Set, the agent connects to Matgate itself and keeps
    // that connection - for a machine Matgate cannot reach (no open port, behind a router). Matgate then uses
    // this connection for everything, the tunnel included.
    public string MatgateUrl { get; set; } = "";
}

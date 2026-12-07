// Téléphone Android (câble USB) -> manette virtuelle sur Windows.
//   type "xbox" -> manette Xbox 360 virtuelle
//   type "ps"   -> manette DualShock 4 virtuelle (reconnue comme manette PlayStation)
//
// Protocole : l'appli se connecte à 127.0.0.1:5555 et envoie
//   1) une ligne  {"type":"xbox"}  ou  {"type":"ps"}
//   2) puis une ligne JSON par état de manette :
// {
//   "buttons": {"A":1,"B":0,"X":0,"Y":0,"LB":0,"RB":0,"START":0,"BACK":0,
//               "L3":0,"R3":0,"UP":0,"DOWN":0,"LEFT":0,"RIGHT":0,
//               "HOME":0,"TOUCHPAD":0},
//   "lx":0.0, "ly":0.0, "rx":0.0, "ry":0.0,   // sticks : -1.0 à 1.0 (haut = +1)
//   "lt":0.0, "rt":0.0                         // gâchettes : 0.0 à 1.0
// }

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.DualShock4;
using Nefarius.ViGEm.Client.Targets.Xbox360;

const int Port = 5555;

// Utilise adb.exe placé à côté du .exe s'il existe, sinon celui du PATH.
string localAdb = Path.Combine(AppContext.BaseDirectory, "adb.exe");
string adb = File.Exists(localAdb) ? localAdb : "adb";

var xboxButtons = new Dictionary<string, Xbox360Button>
{
    ["A"] = Xbox360Button.A,
    ["B"] = Xbox360Button.B,
    ["X"] = Xbox360Button.X,
    ["Y"] = Xbox360Button.Y,
    ["LB"] = Xbox360Button.LeftShoulder,
    ["RB"] = Xbox360Button.RightShoulder,
    ["START"] = Xbox360Button.Start,
    ["BACK"] = Xbox360Button.Back,
    ["L3"] = Xbox360Button.LeftThumb,
    ["R3"] = Xbox360Button.RightThumb,
    ["UP"] = Xbox360Button.Up,
    ["DOWN"] = Xbox360Button.Down,
    ["LEFT"] = Xbox360Button.Left,
    ["RIGHT"] = Xbox360Button.Right,
    ["HOME"] = Xbox360Button.Guide,
};

ViGEmClient vigem;
try
{
    vigem = new ViGEmClient();
}
catch (Exception)
{
    Console.WriteLine("Pilote ViGEmBus introuvable. Installe-le puis relance le programme.");
    Console.WriteLine("Appuie sur Entrée pour quitter.");
    Console.ReadLine();
    return;
}

var listener = new TcpListener(IPAddress.Loopback, Port);
listener.Start();

Console.WriteLine("En attente du téléphone (câble USB + débogage USB activé)...");

bool wasConnected = false;
while (true)
{
    bool connected = PhoneConnected();
    if (connected && !wasConnected)
    {
        Console.WriteLine("Téléphone détecté.");
        RunAdb($"reverse tcp:{Port} tcp:{Port}");
    }
    else if (!connected && wasConnected)
    {
        Console.WriteLine("Téléphone débranché.");
    }
    wasConnected = connected;

    if (!connected)
    {
        Thread.Sleep(2000);
        continue;
    }

    if (!listener.Pending())
    {
        Thread.Sleep(200);
        continue;
    }

    using var tcp = listener.AcceptTcpClient();
    HandleClient(tcp);
}

// ---------------------------------------------------------------------------
// adb

string RunAdb(string args)
{
    try
    {
        var psi = new ProcessStartInfo(adb, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(5000);
        return output;
    }
    catch
    {
        return "";
    }
}

bool PhoneConnected()
{
    foreach (var line in RunAdb("devices").Split('\n').Skip(1))
    {
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[1] == "device") return true;
    }
    return false;
}

// ---------------------------------------------------------------------------
// Connexion de l'appli

void HandleClient(TcpClient tcp)
{
    try
    {
        tcp.NoDelay = true;
        using var reader = new StreamReader(tcp.GetStream());

        string? first = reader.ReadLine();
        if (first == null) return;

        // 1re ligne : {"type":"xbox"} ou {"type":"ps"} (sinon : Xbox par défaut)
        string type = "xbox";
        string? pending = null;
        try
        {
            using var doc = JsonDocument.Parse(first);
            if (doc.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                type = t.GetString() ?? "xbox";
            else
                pending = first;
        }
        catch (JsonException) { }

        if (type == "ps") RunDs4(reader, pending);
        else RunXbox(reader, pending);
    }
    catch (IOException) { }
}

void Pump(StreamReader reader, string? pending, Action<JsonElement> apply)
{
    string? line = pending;
    while (true)
    {
        if (!string.IsNullOrEmpty(line))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                apply(doc.RootElement);
            }
            catch (JsonException) { }
        }
        line = reader.ReadLine();
        if (line == null) break;
    }
}

// ---------------------------------------------------------------------------
// Xbox 360

void RunXbox(StreamReader reader, string? pending)
{
    Console.WriteLine("Appli connectée : manette Xbox 360 virtuelle créée.");
    var pad = vigem.CreateXbox360Controller();
    pad.AutoSubmitReport = false;
    pad.Connect();
    try
    {
        Pump(reader, pending, root => ApplyXbox(pad, root));
    }
    finally
    {
        pad.Disconnect();
        Console.WriteLine("Appli déconnectée : manette virtuelle supprimée.");
    }
}

void ApplyXbox(IXbox360Controller pad, JsonElement root)
{
    JsonElement pressed = default;
    bool hasButtons = root.TryGetProperty("buttons", out pressed);
    foreach (var (name, btn) in xboxButtons)
    {
        bool down = hasButtons && pressed.TryGetProperty(name, out var v) && IsTrue(v);
        pad.SetButtonState(btn, down);
    }

    pad.SetAxisValue(Xbox360Axis.LeftThumbX, ToAxis(Num(root, "lx")));
    pad.SetAxisValue(Xbox360Axis.LeftThumbY, ToAxis(Num(root, "ly")));
    pad.SetAxisValue(Xbox360Axis.RightThumbX, ToAxis(Num(root, "rx")));
    pad.SetAxisValue(Xbox360Axis.RightThumbY, ToAxis(Num(root, "ry")));
    pad.SetSliderValue(Xbox360Slider.LeftTrigger, ToTrigger(Num(root, "lt")));
    pad.SetSliderValue(Xbox360Slider.RightTrigger, ToTrigger(Num(root, "rt")));

    pad.SubmitReport();
}

// ---------------------------------------------------------------------------
// PlayStation (DualShock 4 virtuelle)

void RunDs4(StreamReader reader, string? pending)
{
    Console.WriteLine("Appli connectée : manette PlayStation (DualShock 4) virtuelle créée.");
    var pad = vigem.CreateDualShock4Controller();
    pad.AutoSubmitReport = false;
    pad.Connect();
    try
    {
        Pump(reader, pending, root => ApplyDs4(pad, root));
    }
    finally
    {
        pad.Disconnect();
        Console.WriteLine("Appli déconnectée : manette virtuelle supprimée.");
    }
}

void ApplyDs4(IDualShock4Controller pad, JsonElement root)
{
    JsonElement pressed = default;
    bool hasButtons = root.TryGetProperty("buttons", out pressed);
    bool Down(string name) => hasButtons && pressed.TryGetProperty(name, out var v) && IsTrue(v);

    pad.SetButtonState(DualShock4Button.Cross, Down("A"));
    pad.SetButtonState(DualShock4Button.Circle, Down("B"));
    pad.SetButtonState(DualShock4Button.Square, Down("X"));
    pad.SetButtonState(DualShock4Button.Triangle, Down("Y"));
    pad.SetButtonState(DualShock4Button.ShoulderLeft, Down("LB"));
    pad.SetButtonState(DualShock4Button.ShoulderRight, Down("RB"));
    pad.SetButtonState(DualShock4Button.Share, Down("BACK"));
    pad.SetButtonState(DualShock4Button.Options, Down("START"));
    pad.SetButtonState(DualShock4Button.ThumbLeft, Down("L3"));
    pad.SetButtonState(DualShock4Button.ThumbRight, Down("R3"));
    pad.SetButtonState(DualShock4SpecialButton.Ps, Down("HOME"));
    pad.SetButtonState(DualShock4SpecialButton.Touchpad, Down("TOUCHPAD"));

    pad.SetDPadDirection(ToDpad(Down("UP"), Down("DOWN"), Down("LEFT"), Down("RIGHT")));

    pad.SetAxisValue(DualShock4Axis.LeftThumbX, ToDs4Axis(Num(root, "lx")));
    pad.SetAxisValue(DualShock4Axis.LeftThumbY, ToDs4Axis(-Num(root, "ly")));
    pad.SetAxisValue(DualShock4Axis.RightThumbX, ToDs4Axis(Num(root, "rx")));
    pad.SetAxisValue(DualShock4Axis.RightThumbY, ToDs4Axis(-Num(root, "ry")));

    float lt = Num(root, "lt"), rt = Num(root, "rt");
    pad.SetSliderValue(DualShock4Slider.LeftTrigger, ToTrigger(lt));
    pad.SetSliderValue(DualShock4Slider.RightTrigger, ToTrigger(rt));
    pad.SetButtonState(DualShock4Button.TriggerLeft, lt > 0.5f);
    pad.SetButtonState(DualShock4Button.TriggerRight, rt > 0.5f);

    pad.SubmitReport();
}

DualShock4DPadDirection ToDpad(bool up, bool down, bool left, bool right)
{
    if (up && right) return DualShock4DPadDirection.Northeast;
    if (up && left) return DualShock4DPadDirection.Northwest;
    if (down && right) return DualShock4DPadDirection.Southeast;
    if (down && left) return DualShock4DPadDirection.Southwest;
    if (up) return DualShock4DPadDirection.North;
    if (down) return DualShock4DPadDirection.South;
    if (left) return DualShock4DPadDirection.West;
    if (right) return DualShock4DPadDirection.East;
    return DualShock4DPadDirection.None;
}

// ---------------------------------------------------------------------------
// Utilitaires

bool IsTrue(JsonElement v) => v.ValueKind switch
{
    JsonValueKind.True => true,
    JsonValueKind.Number => v.GetDouble() != 0,
    _ => false,
};

float Num(JsonElement root, string name) =>
    root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
        ? v.GetSingle()
        : 0f;

short ToAxis(float f) => (short)(Math.Clamp(f, -1f, 1f) * 32767f);

byte ToDs4Axis(float f) => (byte)(128f + Math.Clamp(f, -1f, 1f) * 127f);

byte ToTrigger(float f) => (byte)(Math.Clamp(f, 0f, 1f) * 255f);

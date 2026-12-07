// Téléphone Android (câble USB) -> manette Xbox 360 virtuelle sur Windows.
//
// Protocole : une ligne JSON par état de manette, envoyée par l'appli à 127.0.0.1:5555
// {
//   "buttons": {"A":1,"B":0,"X":0,"Y":0,"LB":0,"RB":0,"START":0,"BACK":0,
//               "L3":0,"R3":0,"UP":0,"DOWN":0,"LEFT":0,"RIGHT":0},
//   "lx":0.0, "ly":0.0, "rx":0.0, "ry":0.0,   // sticks : -1.0 à 1.0 (haut = +1)
//   "lt":0.0, "rt":0.0                         // gâchettes : 0.0 à 1.0
// }

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

const int Port = 5555;

// Utilise adb.exe placé à côté du .exe s'il existe, sinon celui du PATH.
string localAdb = Path.Combine(AppContext.BaseDirectory, "adb.exe");
string adb = File.Exists(localAdb) ? localAdb : "adb";

var buttons = new Dictionary<string, Xbox360Button>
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

void HandleClient(TcpClient tcp)
{
    Console.WriteLine("Appli connectée : manette virtuelle créée.");
    var pad = vigem.CreateXbox360Controller();
    pad.AutoSubmitReport = false;
    pad.Connect();
    try
    {
        tcp.NoDelay = true;
        using var reader = new StreamReader(tcp.GetStream());
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            try { Apply(pad, line); }
            catch (JsonException) { }
        }
    }
    catch (IOException) { }
    finally
    {
        pad.Disconnect();
        Console.WriteLine("Appli déconnectée : manette virtuelle supprimée.");
    }
}

void Apply(IXbox360Controller pad, string line)
{
    using var doc = JsonDocument.Parse(line);
    var root = doc.RootElement;

    JsonElement pressed = default;
    bool hasButtons = root.TryGetProperty("buttons", out pressed);
    foreach (var (name, btn) in buttons)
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

byte ToTrigger(float f) => (byte)(Math.Clamp(f, 0f, 1f) * 255f);

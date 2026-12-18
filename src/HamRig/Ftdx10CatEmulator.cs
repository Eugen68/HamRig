using System.Globalization;
using System.Text;

namespace HamRig;

/// <summary>Un schimb pe portul emulat: comanda primita de la program si raspunsul nostru.</summary>
/// <param name="Command">Comanda fara ';' (ex. "FA", "FA014080000", "MD0C").</param>
/// <param name="Reply">Raspunsul trimis (cu ';'), null = niciun raspuns (comanda de setare sau statia deconectata).</param>
/// <param name="Known">Comanda e emulata; false = necunoscuta (raspuns "?;") sau neaplicata (split).</param>
/// <param name="Note">Explicatie: "statia deconectata", "split: neaplicat", eroarea statiei...</param>
public sealed record CatExchange(DateTime Utc, string Command, string? Reply, bool Known, string? Note = null);

/// <summary>
/// O statie Yaesu FTDX10 "falsa" pe un port COM (de obicei un capat al unei perechi virtuale, com0com): un program
/// care vrea portul statiei (N1MM Logger+) se conecteaza la celalalt capat si crede ca vorbeste cu un FTDX10.
/// Programul nostru ramane singurul care vorbeste cu statia reala (<see cref="IRig"/>, oricare ar fi ea: FTX-1,
/// FTDX10, IC-7300 prin OmniRig sau Hamlib). Citirile (FA, FB, MD0, IF, TX, ST, FT...) primesc raspuns din starea
/// cunoscuta, fara sa ajunga la statie; comenzile (frecventa, mod, VFO-B, PTT) trec la statie prin <see cref="IRig"/>.
/// Comenzile necunoscute primesc "?;", ca de la statia reala. Cu statia deconectata nu raspundem deloc (ca o statie
/// oprita). Fiecare schimb apare in <see cref="Exchanged"/> (pentru jurnal).
/// </summary>
public sealed class Ftdx10CatEmulator : IDisposable
{
    /// <summary>Raspunsul FTDX10 la "ID;".</summary>
    public const string RadioId = "0761";

    private readonly IRig _rig;
    private readonly ISerialLine _line;
    private readonly Func<DateTime> _now;
    private readonly object _lock = new();
    private readonly StringBuilder _buffer = new();
    private bool _autoInfo;
    private bool _disposed;
    // ce a cerut programul si statia inca n-a confirmat: raspundem cu valoarea ceruta, ca statia reala
    private (long Hz, DateTime Until)? _wantA, _wantB;
    private (RigMode Mode, DateTime Until)? _wantMode;
    private RigState _sent;   // ultima stare anuntata cu AI1

    /// <summary>Deschide portul (8N1, fara control de flux).</summary>
    /// <exception cref="RigException">Portul nu exista sau e ocupat.</exception>
    public Ftdx10CatEmulator(IRig rig, string portName, int baud = 38400)
        : this(rig, SerialPortLine.Open(portName, baud), () => DateTime.UtcNow)
    {
    }

    internal Ftdx10CatEmulator(IRig rig, ISerialLine line, Func<DateTime> now)
    {
        _rig = rig;
        _line = line;
        _now = now;
        _sent = rig.State;
        _line.TextReceived += OnText;
        _line.Failed += OnFailed;
        _rig.StateChanged += OnRigState;
    }

    public string PortName => _line.PortName;

    /// <summary>Cat timp raspundem cu valoarea ceruta pana o confirma statia (ms).</summary>
    internal int HoldMs { get; set; } = 1500;

    /// <summary>Fiecare comanda primita, cu raspunsul (pe firul portului).</summary>
    public event Action<CatExchange>? Exchanged;

    /// <summary>Portul a dat eroare (perechea virtuala a disparut).</summary>
    public event Action<Exception>? Failed;

    private void OnFailed(Exception e) => Failed?.Invoke(e);

    private void OnText(string text)
    {
        var commands = new List<string>();
        lock (_lock)
        {
            if (_disposed) return;
            foreach (char c in text)
            {
                if (c == ';')
                {
                    commands.Add(_buffer.ToString());
                    _buffer.Clear();
                }
                else if (!char.IsWhiteSpace(c) && !char.IsControl(c) && _buffer.Length < 256)
                {
                    _buffer.Append(char.ToUpperInvariant(c));
                }
            }
        }
        var replies = new StringBuilder();
        foreach (string cmd in commands)
        {
            if (cmd.Length == 0) continue;
            var x = Handle(cmd);
            if (x.Reply != null) replies.Append(x.Reply);
            Exchanged?.Invoke(x);
        }
        if (replies.Length > 0) _line.Write(replies.ToString());
    }

    /// <summary>O comanda (fara ';'): raspunsul si ce s-a facut.</summary>
    internal CatExchange Handle(string cmd)
    {
        var now = _now();
        var s = _rig.State;
        if (!s.Connected) return new CatExchange(now, cmd, null, true, "statia deconectata");
        string p = cmd.Length >= 2 ? cmd[..2] : cmd;
        string arg = cmd.Length > 2 ? cmd[2..] : "";
        try
        {
            switch (p)
            {
                case "ID" when arg == "":
                    return Ok(now, cmd, "ID" + RadioId + ";");
                case "PS" when arg == "":
                    return Ok(now, cmd, "PS1;");
                case "VS" when arg == "":
                    return Ok(now, cmd, "VS0;");
                case "AI" when arg == "":
                    lock (_lock) return Ok(now, cmd, _autoInfo ? "AI1;" : "AI0;");
                case "AI" when arg is "0" or "1":
                    lock (_lock)
                    {
                        _autoInfo = arg == "1";
                        _sent = s;
                    }
                    return Ok(now, cmd, null);
                case "FA" or "FB" when arg == "":
                    return Ok(now, cmd, p + Hz(p == "FA" ? FreqA(s, now) : FreqB(s, now)) + ";");
                case "FA" or "FB" when arg.Length == 9 && arg.All(char.IsAsciiDigit):
                {
                    long hz = long.Parse(arg, CultureInfo.InvariantCulture);
                    if (hz <= 0) return Bad(now, cmd);
                    lock (_lock)
                    {
                        if (p == "FA") _wantA = (hz, now.AddMilliseconds(HoldMs));
                        else _wantB = (hz, now.AddMilliseconds(HoldMs));
                    }
                    if (p == "FA") _rig.SetFrequency(hz); else _rig.SetFrequencyB(hz);
                    return Ok(now, cmd, null);
                }
                case "MD" when arg == "0":
                    return YaesuCat.ModeCode(Mode(s, now)) is { } code ? Ok(now, cmd, "MD0" + code + ";") : Ok(now, cmd, "MD02;", "mod necunoscut, raspuns USB");
                case "MD" when arg.Length == 2 && arg[0] == '0':
                {
                    var mode = YaesuCat.ModeFromCode(arg[1]);
                    if (mode == RigMode.Unknown) return Bad(now, cmd);
                    lock (_lock) _wantMode = (mode, now.AddMilliseconds(HoldMs));
                    _rig.SetMode(mode);
                    return Ok(now, cmd, null);
                }
                case "TX" when arg == "":
                    return Ok(now, cmd, s.Transmitting ? "TX1;" : "TX0;");
                case "TX" when arg is "0" or "1" or "2":
                    _rig.SetPtt(arg != "0");
                    return Ok(now, cmd, null);
                case "ST" when arg == "":
                    return Ok(now, cmd, s.Split ? "ST1;" : "ST0;");
                case "FT" when arg == "":
                    return Ok(now, cmd, s.Split ? "FT1;" : "FT0;");
                case "ST" when arg is "0" or "1" or "2":
                case "FT" when arg is "0" or "1":
                    // IRig nu schimba split-ul: comanda e primita (ca la statie), dar nu se aplica
                    return new CatExchange(now, cmd, null, false, "split: neaplicat");
                case "IF" when arg == "":
                    return Ok(now, cmd, Info("IF", FreqA(s, now), Mode(s, now)));
                case "OI" when arg == "":
                    return Ok(now, cmd, Info("OI", FreqB(s, now), Mode(s, now)));
                default:
                    return Bad(now, cmd);
            }
        }
        catch (Exception e)
        {
            return new CatExchange(now, cmd, null, true, "eroare: " + e.Message);
        }
    }

    private static CatExchange Ok(DateTime now, string cmd, string? reply, string? note = null) => new(now, cmd, reply, true, note);

    private static CatExchange Bad(DateTime now, string cmd) => new(now, cmd, "?;", false);

    private static string Hz(long hz) => Math.Clamp(hz, 0, 999_999_999).ToString("D9", CultureInfo.InvariantCulture);

    /// <summary>
    /// IF / OI la FTDX10: canal de memorie (3), frecventa (9), clarifier (+0000), RX clar, TX clar, mod, VFO (0),
    /// CTCSS, 00, shift. Ex. "IF000014080000+000000C00000;".
    /// </summary>
    internal static string Info(string p, long hz, RigMode mode) =>
        p + "000" + Hz(hz) + "+0000" + "00" + (YaesuCat.ModeCode(mode) ?? '2') + "0" + "0" + "00" + "0" + ";";

    private long FreqA(RigState s, DateTime now)
    {
        lock (_lock)
        {
            if (_wantA is { } w && now < w.Until && s.FrequencyHz != w.Hz) return w.Hz;
            _wantA = null;
            return s.FrequencyHz;
        }
    }

    private long FreqB(RigState s, DateTime now)
    {
        lock (_lock)
        {
            if (_wantB is { } w && now < w.Until && s.VfoBHz != w.Hz) return w.Hz;
            _wantB = null;
            return s.VfoBHz > 0 ? s.VfoBHz : s.FrequencyHz;
        }
    }

    private RigMode Mode(RigState s, DateTime now)
    {
        lock (_lock)
        {
            if (_wantMode is { } w && now < w.Until && s.Mode != w.Mode) return w.Mode;
            _wantMode = null;
            return s.Mode;
        }
    }

    // AI1: ca statia reala, anuntam singuri frecventa, modul, VFO-B si emisia cand se schimba
    private void OnRigState(RigState s)
    {
        var text = new StringBuilder();
        lock (_lock)
        {
            if (_disposed || !_autoInfo || !s.Connected) { _sent = s; return; }
            if (s.FrequencyHz != _sent.FrequencyHz && s.FrequencyHz > 0) text.Append("FA").Append(Hz(s.FrequencyHz)).Append(';');
            if (s.VfoBHz != _sent.VfoBHz && s.VfoBHz > 0) text.Append("FB").Append(Hz(s.VfoBHz)).Append(';');
            if (s.Mode != _sent.Mode && YaesuCat.ModeCode(s.Mode) is { } c) text.Append("MD0").Append(c).Append(';');
            if (s.Transmitting != _sent.Transmitting) text.Append(s.Transmitting ? "TX1;" : "TX0;");
            _sent = s;
        }
        if (text.Length > 0) _line.Write(text.ToString());
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _rig.StateChanged -= OnRigState;
        _line.TextReceived -= OnText;
        _line.Failed -= OnFailed;
        _line.Dispose();
    }
}

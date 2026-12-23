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
/// Citirile necunoscute primesc "?;", ca de la statia reala; setarile necunoscute nu primesc nimic (un raspuns in plus
/// ar decala toate raspunsurile urmatoare). Cu statia deconectata nu raspundem deloc (ca o statie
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
    private RigMode? _asked;   // ultimul mod cerut de program (pastrat cat timp statia e in modul echivalent)
    private RigState _sent;   // ultima stare anuntata cu AI1
    // reglaje pe care statia reala le are, dar IRig nu le schimba: tinem minte ce a pus programul, ca sa le citeasca inapoi
    private int _afGain = 128, _micGain = 50;
    private bool _vox;
    private readonly object _io = new();   // un pachet primit = raspunsurile lui, in ordine
    // PTT-ul pornit de program (TX1): cand a pornit si timer-ul care il opreste daca programul nu-l mai opreste
    private DateTime? _pttSince;
    private Timer? _pttTimer;

    /// <summary>Deschide portul (8N1, fara control de flux).</summary>
    /// <exception cref="RigException">Portul nu exista sau e ocupat.</exception>
    public Ftdx10CatEmulator(IRig rig, string portName, int baud = 38400)
        : this(rig, SerialPortLine.Open(portName, baud, readThread: true), () => DateTime.UtcNow)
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

    /// <summary>
    /// Cel mult atat tine emisia pornita de program (TX1) fara TX0: daca programul se blocheaza sau pica, PTT-ul se
    /// opreste singur (ca limita emitatorului RTTY). 0 = fara limita.
    /// </summary>
    public int MaxPttSeconds { get; set; } = 180;

    /// <summary>PTT-ul pornit de program a fost oprit de emulator (limita de timp, port pierdut, oprire): motivul.</summary>
    public event Action<string>? PttReleased;

    /// <summary>Fiecare comanda primita, cu raspunsul (pe firul portului).</summary>
    public event Action<CatExchange>? Exchanged;

    /// <summary>Portul a dat eroare (perechea virtuala a disparut).</summary>
    public event Action<Exception>? Failed;

    private void OnFailed(Exception e)
    {
        // perechea virtuala a disparut: programul nu mai poate trimite TX0
        ReleasePtt("portul emulat a dat eroare");
        Failed?.Invoke(e);
    }

    /// <summary>Opreste PTT-ul pornit de program, daca mai e pornit (o singura data).</summary>
    private void ReleasePtt(string reason)
    {
        Timer? timer;
        lock (_lock)
        {
            if (_pttSince == null) return;
            _pttSince = null;
            timer = _pttTimer;
            _pttTimer = null;
        }
        timer?.Dispose();
        try { _rig.SetPtt(false); } catch { /* statia pierduta: nimic de oprit */ }
        Exchanged?.Invoke(new CatExchange(_now(), "TX0", null, true, "PTT oprit de emulator: " + reason));
        PttReleased?.Invoke(reason);
    }

    /// <summary>Verificarea limitei (timer-ul; testele o cheama direct).</summary>
    internal void CheckPtt()
    {
        DateTime? since;
        lock (_lock) since = _pttSince;
        if (since is { } t && MaxPttSeconds > 0 && _now() - t >= TimeSpan.FromSeconds(MaxPttSeconds))
            ReleasePtt($"limita de {MaxPttSeconds} s fara TX0 de la program");
    }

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
        lock (_io)
        {
            var replies = new StringBuilder();
            var done = new List<CatExchange>(commands.Count);
            foreach (string cmd in commands)
            {
                if (cmd.Length == 0) continue;
                var x = Handle(cmd);
                if (x.Reply != null) replies.Append(x.Reply);
                done.Add(x);
            }
            // raspunsul pleaca inainte de jurnal: programul nu asteapta dupa disc
            if (replies.Length > 0) _line.Write(replies.ToString());
            foreach (var x in done) Exchanged?.Invoke(x);
        }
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
                    lock (_lock)
                    {
                        _wantMode = (mode, now.AddMilliseconds(HoldMs));
                        _asked = mode;
                    }
                    _rig.SetMode(mode);
                    return Ok(now, cmd, null);
                }
                case "TX" when arg == "":
                    return Ok(now, cmd, s.Transmitting ? "TX1;" : "TX0;");
                case "TX" when arg is "0" or "1" or "2":
                {
                    bool on = arg != "0";
                    Timer? old;
                    lock (_lock)
                    {
                        old = _pttTimer;
                        _pttTimer = null;
                        _pttSince = null;
                        if (on && !_disposed)
                        {
                            _pttSince = now;
                            if (MaxPttSeconds > 0)
                                _pttTimer = new Timer(_ => CheckPtt(), null, TimeSpan.FromSeconds(MaxPttSeconds), TimeSpan.FromSeconds(1));
                        }
                    }
                    old?.Dispose();
                    _rig.SetPtt(on);
                    return Ok(now, cmd, null);
                }
                case "ST" when arg == "":
                    return Ok(now, cmd, s.Split ? "ST1;" : "ST0;");
                case "FT" when arg == "":
                    return Ok(now, cmd, s.Split ? "FT1;" : "FT0;");
                case "ST" when arg is "0" or "1" or "2":
                case "FT" when arg is "0" or "1" or "2" or "3":
                {
                    // ST0 / FT0 / FT2 = emisia pe VFO-A (fara split); cand statia e deja asa, nu e nimic de facut
                    bool wantSplit = p == "ST" ? arg != "0" : arg is "1" or "3";
                    if (wantSplit == s.Split) return Ok(now, cmd, null);
                    // IRig nu schimba split-ul: comanda e primita (ca la statie), dar nu se aplica
                    return new CatExchange(now, cmd, null, false, "split: neaplicat");
                }
                case "VS" when arg is "0" or "1":
                    // FTDX10 are un singur receptor: VFO-A ramane cel activ
                    return new CatExchange(now, cmd, null, arg == "0", arg == "0" ? null : "VFO-B activ: neaplicat");
                case "MD" when arg.Length == 2 && arg[0] == '1':
                    // modul receptorului secundar (FTDX101); FTDX10 nu-l are
                    return new CatExchange(now, cmd, null, false, "receptor secundar: neaplicat");
                case "AG" when arg == "0":
                    lock (_lock) return Ok(now, cmd, "AG0" + _afGain.ToString("D3", CultureInfo.InvariantCulture) + ";");
                case "AG" when arg.Length == 4 && arg[0] == '0' && Digits(arg[1..], 0, 255) is { } ag:
                    lock (_lock) _afGain = ag;
                    return Ok(now, cmd, null, "volum: doar tinut minte");
                case "MG" when arg == "":
                    lock (_lock) return Ok(now, cmd, "MG" + _micGain.ToString("D3", CultureInfo.InvariantCulture) + ";");
                case "MG" when Digits(arg, 0, 100) is { } mg && arg.Length == 3:
                    lock (_lock) _micGain = mg;
                    return Ok(now, cmd, null, "microfon: doar tinut minte");
                case "VX" when arg == "":
                    lock (_lock) return Ok(now, cmd, _vox ? "VX1;" : "VX0;");
                case "VX" when arg is "0" or "1":
                    lock (_lock) _vox = arg == "1";
                    return Ok(now, cmd, null, "VOX: doar tinut minte");
                case "IF" when arg == "":
                    return Ok(now, cmd, Info("IF", FreqA(s, now), Mode(s, now)));
                case "OI" when arg == "":
                    return Ok(now, cmd, Info("OI", FreqB(s, now), Mode(s, now)));
                default:
                    // o comanda de setare (cu parametri) nu primeste niciodata raspuns: un "?;" in plus ar fi citit de program
                    // ca raspuns la urmatoarea lui intrebare si toate raspunsurile ar ramane decalate
                    return IsQuery(cmd) ? Bad(now, cmd) : new CatExchange(now, cmd, null, false, "setare necunoscuta: ignorata");
            }
        }
        catch (Exception e)
        {
            return new CatExchange(now, cmd, null, true, "eroare: " + e.Message);
        }
    }

    /// <summary>
    /// Forma de citire a comenzilor Yaesu: doua litere, sau doua litere si cifra de receptor / canal (AG0, MD0, SH0...).
    /// Ce e mai lung are parametri, deci e o setare.
    /// </summary>
    internal static bool IsQuery(string cmd) => cmd.Length <= 2 || (cmd.Length == 3 && cmd[2] is '0' or '1');

    private static int? Digits(string s, int min, int max) =>
        s.Length > 0 && s.All(char.IsAsciiDigit) && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v >= min && v <= max ? v : null;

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

    /// <summary>Acelasi mod pentru statie, scris altfel (RTTY si DATA pe aceeasi banda laterala, la OmniRig).</summary>
    internal static bool Same(RigMode a, RigMode b) => a == b
        || (a, b) is (RigMode.RttyL, RigMode.DataL) or (RigMode.DataL, RigMode.RttyL) or (RigMode.RttyU, RigMode.DataU) or (RigMode.DataU, RigMode.RttyU);

    private RigMode Mode(RigState s, DateTime now)
    {
        lock (_lock)
        {
            if (_wantMode is { } w && now < w.Until && s.Mode != w.Mode) return w.Mode;
            _wantMode = null;
            // OmniRig nu deosebeste RTTY de DATA: dupa "RTTY-L" cerut de program statia apare ca DATA-L. Cat timp statia
            // ramane in modul echivalent, programul vede ce a cerut (altfel ar crede ca s-a schimbat modul)
            if (_asked is { } a && Same(a, s.Mode)) return a;
            _asked = null;
            return s.Mode;
        }
    }

    // AI1: ca statia reala, anuntam singuri frecventa, modul, VFO-B si emisia cand se schimba
    private void OnRigState(RigState s)
    {
        var text = new StringBuilder();
        Timer? stale = null;
        lock (_lock)
        {
            // emisia oprita de altcineva (STOP in program, butonul statiei): limita nu mai are ce opri. Primele secunde
            // dupa TX1 statia poate inca raporta receptie
            if (_pttSince is { } t && !s.Transmitting && s.Connected && _now() - t > TimeSpan.FromSeconds(3))
            {
                _pttSince = null;
                stale = _pttTimer;
                _pttTimer = null;
            }
            if (_disposed || !_autoInfo || !s.Connected) { _sent = s; stale?.Dispose(); return; }
            if (s.FrequencyHz != _sent.FrequencyHz && s.FrequencyHz > 0) text.Append("FA").Append(Hz(s.FrequencyHz)).Append(';');
            if (s.VfoBHz != _sent.VfoBHz && s.VfoBHz > 0) text.Append("FB").Append(Hz(s.VfoBHz)).Append(';');
            if (s.Mode != _sent.Mode && YaesuCat.ModeCode(s.Mode) is { } c) text.Append("MD0").Append(c).Append(';');
            if (s.Transmitting != _sent.Transmitting) text.Append(s.Transmitting ? "TX1;" : "TX0;");
            _sent = s;
        }
        stale?.Dispose();
        if (text.Length > 0) _line.Write(text.ToString());
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        // emulatorul oprit cu emisia pornita de program: programul nu mai poate trimite TX0
        ReleasePtt("emulatorul a fost oprit");
        _rig.StateChanged -= OnRigState;
        _line.TextReceived -= OnText;
        _line.Failed -= OnFailed;
        _line.Dispose();
    }
}

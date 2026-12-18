namespace HamRig;

/// <summary>Modul de lucru al statiei.</summary>
public enum RigMode
{
    Unknown,
    Lsb,
    Usb,
    CwU,
    CwL,
    RttyL,
    RttyU,
    DataL,
    DataU,
    Am,
    AmN,
    Fm,
    FmN,
    DataFm,
    DataFmN,
    Psk,
}

/// <summary>Un pin al portului serial: pentru PTT sau manipulare (FSK / CW).</summary>
public enum SerialPin
{
    None,
    Rts,
    Dtr,
}

/// <summary>Starea statiei, asa cum a raportat-o ultima data.</summary>
/// <param name="Connected">Statia raspunde.</param>
/// <param name="FrequencyHz">Frecventa VFO-ului activ (0 = necunoscuta).</param>
/// <param name="StatusText">Explicatia pentru utilizator ("conectat", "statia nu raspunde", ...).</param>
/// <param name="VfoBHz">Celalalt VFO (de obicei VFO-B, pe care se emite la split; 0 = necunoscut).</param>
/// <param name="Split">Split pornit: receptia pe <paramref name="FrequencyHz"/>, emisia pe <paramref name="VfoBHz"/>.</param>
public sealed record RigState(bool Connected, long FrequencyHz, RigMode Mode, bool Transmitting, string StatusText,
    long VfoBHz = 0, bool Split = false)
{
    /// <summary>Frecventa pe care emite statia: VFO-B la split (cand e cunoscut), altfel cea de receptie.</summary>
    public long TxFrequencyHz => Split && VfoBHz > 0 ? VfoBHz : FrequencyHz;

    public static RigState Disconnected(string text = "deconectat") => new(false, 0, RigMode.Unknown, false, text);
}

/// <summary>O eroare la conectare (port inexistent sau ocupat, statia nu raspunde, OmniRig lipsa).</summary>
public sealed class RigException : Exception
{
    public RigException(string message) : base(message) { }
    public RigException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// O statie radio controlata prin CAT. Aceeasi interfata pentru conectarea directa (Yaesu) si pentru
/// OmniRig. Comenzile nu blocheaza; rezultatul vine prin <see cref="StateChanged"/> (pe un fir din
/// fundal - interfata trebuie sa treaca pe firul UI). Intr-o aplicatie, un singur obiect detine
/// statia si toate modulele il folosesc pe acela.
/// </summary>
public interface IRig : IDisposable
{
    /// <summary>"Yaesu CAT pe COM5", "OmniRig Rig 1".</summary>
    string Description { get; }

    RigState State { get; }

    /// <summary>Starea s-a schimbat (frecventa, mod, emisie, conexiune).</summary>
    event Action<RigState>? StateChanged;

    /// <summary>Deschide legatura si citeste starea; arunca <see cref="RigException"/> daca nu se poate.</summary>
    Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>Inchide legatura (emisia se opreste intai).</summary>
    void Disconnect();

    /// <summary>Frecventa VFO-ului activ (Hz).</summary>
    void SetFrequency(long hz);

    /// <summary>
    /// Frecventa VFO-B (Hz), pe care se emite la split; split-ul nu se schimba. Yaesu: FB; OmniRig: FreqB (daca
    /// statia il permite); Hamlib: frecventa de emisie la split (I).
    /// </summary>
    void SetFrequencyB(long hz);

    void SetMode(RigMode mode);

    /// <summary>
    /// Emisie / receptie: pe pinul ales in setari (RTS/DTR la portul CAT sau la portul de
    /// manipulare). Fara pin ales: la conexiunea directa prin comanda CAT (TX1;), la OmniRig deloc.
    /// </summary>
    void SetPtt(bool transmit);

    /// <summary>Exista port de manipulare configurat (si deschis).</summary>
    bool CanKey { get; }

    /// <summary>
    /// Manipularea: pinul ales (RTS/DTR) al portului de manipulare - la RTTY FSK activ = Space (ca la
    /// FTX-1 / Android), la CW activ = cheie apasata. Temporizarea o face apelantul.
    /// </summary>
    void SetKey(bool down);
}

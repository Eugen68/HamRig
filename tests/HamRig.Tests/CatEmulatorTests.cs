namespace HamRig.Tests;

public class CatEmulatorTests
{
    private sealed class FakeRig : IRig
    {
        public RigState S = new(true, 14_080_000, RigMode.RttyL, false, "conectat", 14_085_000, false);
        public List<string> Calls { get; } = new();
        public string Description => "fake";
        public RigState State => S;
        public event Action<RigState>? StateChanged;
        public void Publish(RigState s) { S = s; StateChanged?.Invoke(s); }
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Disconnect() { }
        public void SetFrequency(long hz) => Calls.Add("A" + hz);
        public void SetFrequencyB(long hz) => Calls.Add("B" + hz);
        public void SetMode(RigMode mode) => Calls.Add("M" + mode);
        public void SetPtt(bool transmit) => Calls.Add("P" + transmit);
        public bool CanKey => false;
        public void SetKey(bool down) { }
        public void Dispose() { }
    }

    /// <summary>Capatul nostru al perechii virtuale: ce scrie emulatorul si ce "trimite" N1MM.</summary>
    private sealed class FakeLine : ISerialLine
    {
        public List<string> Written { get; } = new();
        public event Action<string>? TextReceived;
        public event Action<Exception>? Failed;
        public string PortName => "COM21";
        public void Write(string text) { lock (Written) Written.Add(text); }
        public bool Rts { get; set; }
        public bool Dtr { get; set; }
        public bool Disposed;
        public void Dispose() => Disposed = true;
        public void Send(string s) => TextReceived?.Invoke(s);
        public void Fail() => Failed?.Invoke(new IOException("x"));
        public string All { get { lock (Written) return string.Concat(Written); } }
    }

    private static DateTime _t = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private static (Ftdx10CatEmulator, FakeRig, FakeLine, List<CatExchange>) Make()
    {
        var rig = new FakeRig();
        var line = new FakeLine();
        var emu = new Ftdx10CatEmulator(rig, line, () => _t);
        var log = new List<CatExchange>();
        emu.Exchanged += log.Add;
        return (emu, rig, line, log);
    }

    [Fact]
    public void CitirileRaspundDinStareaStatiei()
    {
        var (_, rig, line, _) = Make();
        line.Send("ID;FA;FB;MD0;TX;ST;FT;PS;AI;");
        Assert.Equal("ID0761;FA014080000;FB014085000;MD06;TX0;ST0;FT0;PS1;AI0;", line.All);
        Assert.Empty(rig.Calls);   // nimic nu ajunge la statie
    }

    [Fact]
    public void IfAreFormatulFtdx10()
    {
        string s = Ftdx10CatEmulator.Info("IF", 14_080_000, RigMode.RttyL);
        Assert.Equal("IF000014080000+000000600000;", s);
        Assert.Equal(28, s.Length);
        Assert.Equal('6', s[21]);   // modul unde il cauta Hamlib (newcat) la FTDX10
        Assert.Equal("014080000", s.Substring(5, 9));
    }

    [Fact]
    public void ComenzileTrecLaStatieSiCitireaImediataArataValoareaCeruta()
    {
        var (_, rig, line, _) = Make();
        // comanda si citirea in acelasi pachet, ca la N1MM; statia n-a confirmat inca
        line.Send("FA014083500;FA;MD0C;MD0;FB014084000;FB;");
        Assert.Equal(new[] { "A14083500", "MDataU", "B14084000" }, rig.Calls);
        Assert.Equal("FA014083500;MD0C;FB014084000;", line.All);
    }

    [Fact]
    public void DupaConfirmareRaspundeStareaReala()
    {
        var (_, rig, line, _) = Make();
        line.Send("FA014083500;");
        // statia a ajuns in alta parte (butonul VFO intre timp): dupa timpul de asteptare conteaza statia
        rig.S = rig.S with { FrequencyHz = 14_090_000 };
        _t = _t.AddSeconds(2);
        line.Send("FA;");
        Assert.Equal("FA014090000;", line.All);
    }

    /// <summary>Emulatorul cu ceasul testului (pentru limita PTT-ului).</summary>
    private static (Ftdx10CatEmulator, FakeRig, FakeLine, Func<DateTime>, Action<double>) MakeClock()
    {
        var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        var rig = new FakeRig();
        var line = new FakeLine();
        var emu = new Ftdx10CatEmulator(rig, line, () => now);
        return (emu, rig, line, () => now, s => now = now.AddSeconds(s));
    }

    [Fact]
    public void PttulProgramuluiSeOpresteLaLimita()
    {
        var (emu, rig, line, _, advance) = MakeClock();
        emu.MaxPttSeconds = 60;
        string? why = null;
        emu.PttReleased += r => why = r;
        line.Send("TX1;");
        rig.S = rig.S with { Transmitting = true };
        advance(59);
        emu.CheckPtt();
        Assert.Equal(new[] { "PTrue" }, rig.Calls);
        advance(2);
        emu.CheckPtt();
        Assert.Equal(new[] { "PTrue", "PFalse" }, rig.Calls);
        Assert.Contains("60 s", why);
        emu.CheckPtt();   // o singura data
        Assert.Equal(2, rig.Calls.Count);
        emu.Dispose();
    }

    [Fact]
    public void Tx0OpresteLimita()
    {
        var (emu, rig, line, _, advance) = MakeClock();
        emu.MaxPttSeconds = 60;
        line.Send("TX1;TX0;");
        advance(120);
        emu.CheckPtt();
        emu.Dispose();
        Assert.Equal(new[] { "PTrue", "PFalse" }, rig.Calls);
    }

    [Fact]
    public void OprireaEmulatoruluiSauPortulPierdutOpresteEmisia()
    {
        var (emu, rig, line, _, _) = MakeClock();
        line.Send("TX1;");
        emu.Dispose();
        Assert.Equal(new[] { "PTrue", "PFalse" }, rig.Calls);

        var (emu2, rig2, line2, _, _) = MakeClock();
        line2.Send("TX1;");
        line2.Fail();
        Assert.Equal(new[] { "PTrue", "PFalse" }, rig2.Calls);
        emu2.Dispose();
        Assert.Equal(2, rig2.Calls.Count);   // nu inca o data
    }

    [Fact]
    public void EmisiaOpritaDeAltcinevaNuMaiEsteOpritaLaLimita()
    {
        var (emu, rig, line, _, advance) = MakeClock();
        emu.MaxPttSeconds = 60;
        line.Send("TX1;");
        rig.Publish(rig.S with { Transmitting = true });
        advance(1);
        rig.Publish(rig.S with { Transmitting = false, FrequencyHz = 14_080_001 });   // inca nu: statia poate intarzia
        advance(10);
        rig.Publish(rig.S with { Transmitting = false, FrequencyHz = 14_080_002 });   // STOP in program
        advance(100);
        emu.CheckPtt();
        emu.Dispose();
        Assert.Equal(new[] { "PTrue" }, rig.Calls);
    }

    [Fact]
    public void PttSiSplit()
    {
        var (_, rig, line, log) = Make();
        line.Send("FT2;ST0;FT0;");   // fara split, ca statia: nimic de facut
        Assert.All(log, x => Assert.True(x.Known));
        line.Send("TX1;TX0;ST1;");
        Assert.Equal(new[] { "PTrue", "PFalse" }, rig.Calls);
        Assert.Equal("", line.All);
        Assert.Equal("split: neaplicat", log[^1].Note);
        Assert.False(log[^1].Known);

        rig.S = rig.S with { Split = true, Transmitting = true };
        line.Send("ST;FT;TX;");
        Assert.Equal("ST1;FT1;TX1;", line.All);
    }

    [Fact]
    public void CitireaNecunoscutaPrimesteSemnulIntrebarii_SetareaNimic()
    {
        var (_, rig, line, log) = Make();
        line.Send("ky hello;RM1;SH0;NA01;");
        // doar citirile (RM1, SH0) primesc "?;"; setarile nu primesc nimic, altfel raspunsurile s-ar decala
        Assert.Equal("?;?;", line.All);
        Assert.Equal("KYHELLO", log[0].Command);
        Assert.All(log, x => Assert.False(x.Known));
        Assert.Equal("setare necunoscuta: ignorata", log[3].Note);
        Assert.Empty(rig.Calls);
    }

    [Fact]
    public void CicluN1mm_DinJurnalulReal()
    {
        // ce trimite N1MM la FTDX10 (jurnalul Cat_20261218_151118Z): setarile nu primesc raspuns, citirile da, in ordine
        var (_, rig, line, _) = Make();
        line.Send("IF;OI;FA;FB;FT;VS;AG0;MG;VX;MD03;MD13;VS0;FT2;FT3;");
        Assert.Equal("IF000014080000+000000600000;OI000014085000+000000600000;FA014080000;FB014085000;FT0;VS0;AG0128;MG050;VX0;", line.All);
        Assert.Equal(new[] { "MCwU" }, rig.Calls);
    }

    [Fact]
    public void VolumMicrofonVoxTinuteMinte()
    {
        var (_, rig, line, _) = Make();
        line.Send("AG0200;MG075;VX1;AG0;MG;VX;AG0999;AG0;");
        Assert.Equal("AG0200;MG075;VX1;AG0200;", line.All);
        Assert.Empty(rig.Calls);
    }

    [Fact]
    public void RttyCerutRamaneRttyCandOmniRigRaspundeData()
    {
        // jurnalul Cat_20261218_153839Z: N1MM cere MD06 (RTTY-L), OmniRig raporteaza DATA-L
        var (_, rig, line, _) = Make();
        rig.S = rig.S with { Mode = RigMode.Usb };
        line.Send("MD06;");
        rig.S = rig.S with { Mode = RigMode.DataL };
        _t = _t.AddSeconds(5);
        line.Send("MD0;IF;");
        Assert.Equal("MD06;IF000014080000+000000600000;", line.All);
        // modul schimbat de la statie (USB): programul il vede
        rig.S = rig.S with { Mode = RigMode.Usb };
        line.Send("MD0;");
        rig.S = rig.S with { Mode = RigMode.DataL };
        line.Send("MD0;");
        Assert.EndsWith("MD02;MD08;", line.All);
    }

    [Theory]
    [InlineData("FA", true)]
    [InlineData("AG0", true)]
    [InlineData("RM1", true)]
    [InlineData("FT2", false)]
    [InlineData("MD0C", false)]
    [InlineData("KYHELLO", false)]
    public void FormaDeCitire(string cmd, bool query) => Assert.Equal(query, Ftdx10CatEmulator.IsQuery(cmd));

    [Fact]
    public void ComandaImpartitaInBucati()
    {
        var (_, _, line, _) = Make();
        line.Send("F");
        line.Send("A");
        line.Send(";\r\nI");
        line.Send("D;");
        Assert.Equal("FA014080000;ID0761;", line.All);
    }

    [Fact]
    public void StatiaDeconectataNuRaspunde()
    {
        var (_, rig, line, log) = Make();
        rig.S = RigState.Disconnected();
        line.Send("FA;FA014000000;");
        Assert.Equal("", line.All);
        Assert.Empty(rig.Calls);
        Assert.Equal("statia deconectata", log[0].Note);
    }

    [Fact]
    public void AutoInformareAnuntaSchimbarile()
    {
        var (emu, rig, line, _) = Make();
        rig.Publish(rig.S with { FrequencyHz = 14_081_000 });
        Assert.Equal("", line.All);   // fara AI1 tacem

        line.Send("AI1;");
        rig.Publish(rig.S with { FrequencyHz = 14_082_000, Mode = RigMode.DataU, Transmitting = true });
        Assert.Equal("FA014082000;MD0C;TX1;", line.All);

        emu.Dispose();
        rig.Publish(rig.S with { FrequencyHz = 14_083_000 });
        Assert.Equal("FA014082000;MD0C;TX1;", line.All);
        Assert.True(line.Disposed);
    }

    [Fact]
    public void EroareaStatieiApareInJurnal()
    {
        var (_, rig, line, log) = Make();
        var bad = new ThrowingRig(rig);
        var emu = new Ftdx10CatEmulator(bad, line, () => _t);
        var l2 = new List<CatExchange>();
        emu.Exchanged += l2.Add;
        line.Send("MD0C;");
        Assert.StartsWith("eroare:", l2[0].Note);
    }

    private sealed class ThrowingRig(IRig inner) : IRig
    {
        public string Description => inner.Description;
        public RigState State => inner.State;
        public event Action<RigState>? StateChanged { add { } remove { } }
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Disconnect() { }
        public void SetFrequency(long hz) => throw new RigException("x");
        public void SetFrequencyB(long hz) => throw new RigException("x");
        public void SetMode(RigMode mode) => throw new RigException("modul nu exista");
        public void SetPtt(bool transmit) { }
        public bool CanKey => false;
        public void SetKey(bool down) { }
        public void Dispose() { }
    }

    [Fact]
    public async Task CapLaCapCuUnYaesuReal()
    {
        // N1MM -> emulator -> YaesuCatRig -> FTX-1 simulat
        var radio = new FakeFtx1("COM5");
        var rig = new YaesuCatRig(new RigSettings { Kind = RigKind.YaesuCat, CatPort = "COM5" }, (_, _) => radio);
        await rig.ConnectAsync();
        var line = new FakeLine();
        using var emu = new Ftdx10CatEmulator(rig, line, () => DateTime.UtcNow);

        line.Send("FA014088000;");
        for (int i = 0; i < 100 && rig.State.FrequencyHz != 14_088_000; i++) await Task.Delay(10);
        Assert.Equal(14_088_000, radio.Frequency);
        Assert.Equal(14_088_000, rig.State.FrequencyHz);
        line.Send("FA;");
        Assert.EndsWith("FA014088000;", line.All);
        rig.Dispose();
    }
}

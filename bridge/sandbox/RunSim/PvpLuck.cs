namespace BazaarSandbox.RunSim;

/// <summary>exp-172 (I-142, env-server --luck): what a PvP's result is worth beyond its own win, in later wins. A
/// loss costs the day's number in prestige (and may call the Fates or end the run), a win counts towards the
/// victories. Gap(day, prestige, wins, Fates used) = V(after a win) - V(after a loss), where V is the expected number of
/// later PvP wins if every PvP were won with probability P (0.5), from these rules alone (dynamic programming over day,
/// prestige, wins and Fates; prestige gains from events ignored). The env-server takes (won - q) * Gap off the reward,
/// q the sparring-averaged win chance: zero mean whatever Gap is, since Gap depends only on the state before the fight
/// and q is unbiased; the closer Gap is to the true cost, the more of the luck it removes.</summary>
public sealed class PvpLuck
{
    public const double P = 0.5;
    private const int Days = 40;
    private readonly int _victories, _fatesAt, _afterFates, _lossPerDay, _maxPrestige;
    private readonly double _winWeight, _tenBonus;
    private readonly double[,,,] _v;  // [day 1..Days+1, prestige 0..max, wins 0..victories-1, fates 0/1]

    public PvpLuck(RunData data, int lossPerDay, double winWeight = 1.0, double tenBonus = 0.0)
    {
        (_victories, _fatesAt, _afterFates, _lossPerDay, _maxPrestige) =
            (data.VictoriesToWin, data.FatesAtOrBelow, data.AfterFates, lossPerDay, data.PrestigeInitial);
        (_winWeight, _tenBonus) = (winWeight, tenBonus);
        _v = new double[Days + 2, _maxPrestige + 1, _victories, 2];
        for (var d = Days; d >= 1; d--)
            for (var p = 0; p <= _maxPrestige; p++)
                for (var w = 0; w < _victories; w++)
                    for (var f = 0; f < 2; f++)
                        _v[d, p, w, f] = P * (_winWeight + AfterWin(d, p, w, f)) + (1 - P) * AfterLoss(d, p, w, f);
    }

    private double AfterWin(int d, int p, int w, int f) => w + 1 >= _victories ? _tenBonus : _v[d + 1, p, w + 1, f];

    private double AfterLoss(int d, int p, int w, int f)
    {
        var left = p - d * _lossPerDay;
        if (left <= _fatesAt && f == 0) return _v[d + 1, Math.Clamp(_afterFates, 0, _maxPrestige), w, 1];
        if (left <= 0) return 0;
        return _v[d + 1, left, w, f];
    }

    /// <summary>Later wins after winning day d's PvP minus after losing it, from the state before the fight.</summary>
    public double Gap(int day, int prestige, int wins, bool fatesUsed)
    {
        if (day < 1 || day > Days || wins < 0 || wins >= _victories) return 0;
        var (p, f) = (Math.Clamp(prestige, 0, _maxPrestige), fatesUsed ? 1 : 0);
        return AfterWin(day, p, wins, f) - AfterLoss(day, p, wins, f);
    }
}

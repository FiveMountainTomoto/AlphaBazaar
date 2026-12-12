namespace BazaarSandbox.RunSim;

/// <summary>exp-171 (I-141): bookkeeping only, no rule reads it. Strength() also counts its sparring
/// wins; Pvp() keeps the count from the Strength() just before its fight, on the same board. The
/// env-server's --sparring-reward averages the PvP result with these fights for the training reward.</summary>
public sealed partial class RunSimulator
{
    private (int Won, int Fights) _strengthWins;

    /// <summary>Sparring wins and fights of the Strength() before the last PvP (with TrackPotential).</summary>
    public (int Won, int Fights) PotentialWins { get; private set; }
}

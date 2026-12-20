namespace SpeedExplorer;

/// <summary>Tracks which asynchronous UI request may still update the current view.</summary>
internal sealed class LatestRequest
{
    private int _generation;

    public int Start() => ++_generation;
    public void Invalidate() => _generation++;
    public bool IsCurrent(int generation) => generation == _generation;
}

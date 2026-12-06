namespace Game.Core
{
    /// <summary>A plain spawner model with the same simple name as the Game.Spawner component.</summary>
    public sealed class Spawner
    {
        public int Count;

        public Spawner(int count)
        {
            Count = count;
        }
    }
}

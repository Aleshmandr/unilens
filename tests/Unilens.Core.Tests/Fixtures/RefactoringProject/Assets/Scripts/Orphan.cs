namespace Arena
{
    // A type nothing uses.
    public class Orphan
    {
        public void Recurse()
        {
            Recurse();
        }
    }
}
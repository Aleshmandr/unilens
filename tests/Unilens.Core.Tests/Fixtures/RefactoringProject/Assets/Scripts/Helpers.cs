namespace Arena
{
    public static class ArenaMath
    {
        public static int Double(int value) => value * 2;

        /// <summary>Not called anywhere.</summary>
        [System.Obsolete("Unused")]
        public static int Triple(int value)
        {
            return value * 3;
        }

        public static int Quadruple(int value) => Double(Double(value));
    }

    public sealed class Scoreboard
    {
        public int Score { get; set; }
    }
}
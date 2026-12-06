namespace Game.Logic
{
    /// <summary>Damage rules shared by every weapon.</summary>
    public class DamageCalculator
    {
        public int Multiplier = 2;

        public int Compute(int baseDamage)
        {
            return baseDamage * Multiplier;
        }

        public static int Clamp(int value, int max)
        {
            return value > max ? max : value;
        }

        private int Secret()
        {
            return 42;
        }
    }

    public interface IArmor
    {
        int Absorb(int damage);
    }
}

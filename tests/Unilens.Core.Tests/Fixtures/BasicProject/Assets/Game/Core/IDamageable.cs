namespace Game.Core
{
    public interface IDamageable
    {
        int Health { get; }

        void TakeDamage(int amount);
    }

    public static class DamageMath
    {
        public static int Scale(int damage, int factor) => damage * factor;

        public static int Scale(int damage, float factor) => (int)(damage * factor);
    }
}

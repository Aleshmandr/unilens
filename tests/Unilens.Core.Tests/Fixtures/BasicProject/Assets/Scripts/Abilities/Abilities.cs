using System;

namespace Game
{
    public interface IAbility
    {
        void Use(Player player);
    }

    [Serializable]
    public class Dash : IAbility
    {
        public float distance = 3f;

        public void Use(Player player)
        {
            player.speed += distance;
        }
    }

    [Serializable]
    public sealed class Shield : IAbility
    {
        public int amount = 10;

        public void Use(Player player)
        {
            player.Heal(amount);
        }
    }
}
using Game.Logic;

namespace Game
{
    public class Plating : IArmor
    {
        public int Absorb(int damage)
        {
            return damage / 2;
        }
    }
}

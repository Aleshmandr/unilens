using Game.Logic;
using UnityEngine;

namespace Game
{
    public class Turret : MonoBehaviour
    {
        private readonly DamageCalculator calculator = new DamageCalculator();

        public int Fire(int power)
        {
            return DamageCalculator.Clamp(calculator.Compute(power), 100);
        }
    }
}

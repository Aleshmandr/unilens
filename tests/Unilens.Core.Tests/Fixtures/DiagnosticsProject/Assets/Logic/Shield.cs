namespace Game.Logic
{
    public class Shield : IArmor
    {
        private readonly DamageCalculator calculator = new DamageCalculator();

        public int Absorb(int damage)
        {
            return DamageCalculator.Clamp(calculator.Compute(damage), 10);
        }
    }
}

namespace Nav.Units
{
    public class Tank : Unit, IArmoredMovable
    {
        public int Armor => 3;

        public override void Fire()
        {
            Shell shell = new Shell(this);
            shell.Launch();
        }

        public override void TakeHit(int damage)
        {
            base.TakeHit(damage - Armor);
        }
    }

    public sealed class HeavyTank : Tank
    {
        public override void TakeHit(int damage)
        {
            base.TakeHit(damage / 2);
        }
    }

    public class Shell
    {
        private readonly Unit owner;

        public Shell(Unit owner)
        {
            this.owner = owner;
        }

        public void Launch()
        {
            owner.TakeHit(1);
        }
    }
}

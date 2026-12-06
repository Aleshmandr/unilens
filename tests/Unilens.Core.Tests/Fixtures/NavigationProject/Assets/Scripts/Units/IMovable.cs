namespace Nav.Units
{
    /// <summary>Something that moves on the battlefield.</summary>
    public interface IMovable
    {
        float Speed { get; }

        void Move(float distance);
    }

    public interface IArmoredMovable : IMovable
    {
        int Armor { get; }
    }
}

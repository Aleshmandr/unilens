using System;

namespace Game.Core
{
    [Serializable]
    public struct Stats
    {
        public int Armor;
        public float Speed;
    }

    public enum Team
    {
        Red,
        Blue,
    }
}

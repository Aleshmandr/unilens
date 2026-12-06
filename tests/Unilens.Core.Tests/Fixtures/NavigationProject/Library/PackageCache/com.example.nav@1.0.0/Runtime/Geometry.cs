namespace Nav.Tools
{
    /// <summary>Small math helpers.</summary>
    public static partial class Geometry
    {
        public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;

        public static float Clamp(float value, float min, float max) => value < min ? min : value > max ? max : value;
    }
}

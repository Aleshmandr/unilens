namespace Example.Tools
{
    public static class MathTools
    {
        public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;
    }
}

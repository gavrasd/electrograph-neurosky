namespace EGNS
{
    internal static class SignalMath
    {
        internal const double UnitConversionFactor = 0.2197265625;

        public static double ToSelectedUnit(short raw, bool unitConversion)
        {
            return unitConversion ? raw * UnitConversionFactor : raw;
        }

        public static double ToSelectedUnit(int raw, bool unitConversion)
        {
            return unitConversion ? raw * UnitConversionFactor : raw;
        }

        public static double FeatureValue(double amplitude, bool powerMode)
        {
            return powerMode ? amplitude * amplitude : amplitude;
        }
    }
}

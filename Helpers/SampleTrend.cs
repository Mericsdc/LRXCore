using System.Windows;
using System.Windows.Media;

namespace LRXCore.Helpers;

internal sealed class SampleTrend(int capacity = 30)
{
    private readonly Queue<double?> _values = new();

    internal Geometry Add(double? value, double? fixedMaximum = null)
    {
        _values.Enqueue(value);
        if (_values.Count > capacity)
            _values.Dequeue();

        if (_values.Count < 2 || value is null)
            return Geometry.Empty;

        var (min, max) = fixedMaximum is double maximum
            ? (0, maximum)
            : (_values.Min() ?? 0, _values.Max() ?? 0);
        double range = Math.Max(1, max - min);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            int index = capacity - _values.Count;
            bool extend = false;
            foreach (var sample in _values)
            {
                double x = index++ * 120.0 / (capacity - 1);
                if (sample is not double measured)
                {
                    extend = false;
                    continue;
                }

                double y = 21 - Math.Clamp((measured - min) / range, 0, 1) * 20;
                if (extend)
                    context.LineTo(new Point(x, y), isStroked: true, isSmoothJoin: true);
                else
                    context.BeginFigure(new Point(x, y), isFilled: false, isClosed: false);
                extend = true;
            }
        }

        geometry.Freeze();
        return geometry;
    }
}

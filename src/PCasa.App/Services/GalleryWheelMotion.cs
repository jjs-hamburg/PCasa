namespace PCasa.App.Services;

// A bounded, time-based wheel impulse. No view or catalog state and no
// timer: the gallery scrollbar's existing render clock drives this model.
public sealed class GalleryWheelMotion
{
    public const double PixelsPerNotch = 96;
    private const double MaxPendingPixels = 1200;
    private const double DecaySeconds = 0.095;
    private double _remaining;
    private double? _lastImpulse;
    private int _direction;

    public bool IsMoving => _remaining != 0;

    public void AddImpulse(int delta, double nowSeconds)
    {
        if (delta == 0 || !double.IsFinite(nowSeconds)) return;
        var direction = -Math.Sign(delta);
        if (_direction != direction)
            Stop(); // no leftover distance or acceleration on reversal

        var interval = _lastImpulse.HasValue ? nowSeconds - _lastImpulse.Value : double.PositiveInfinity;
        // A single slow notch keeps the original 96px distance. Repeated
        // notches accelerate smoothly, with a ceiling and fractional input.
        var cadence = interval >= 0 ? Math.Clamp((0.18 - interval) / 0.14, 0, 1) : 0;
        var notches = Math.Abs(delta / 120d);
        var gain = 1 + 3 * cadence * Math.Min(1, notches);
        _remaining = Math.Clamp(_remaining + direction * notches * PixelsPerNotch * gain,
            -MaxPendingPixels, MaxPendingPixels);
        _direction = direction;
        _lastImpulse = nowSeconds;
    }

    public double Advance(double offset, double extent, double elapsedSeconds)
    {
        if (!IsMoving || !double.IsFinite(offset) || !double.IsFinite(extent) ||
            !double.IsFinite(elapsedSeconds) || extent <= 0)
        {
            Stop();
            return offset;
        }
        // Exponential ease-out, independent of refresh rate; never catch up
        // with a giant jump after a blocked frame.
        var dt = Math.Clamp(elapsedSeconds, 0, 0.05);
        var step = _remaining * (1 - Math.Exp(-dt / DecaySeconds));
        if (Math.Abs(_remaining - step) < 0.5) step = _remaining;
        var target = Math.Clamp(offset + step, 0, extent);
        _remaining -= step;
        if ((target == 0 && _direction < 0) || (target == extent && _direction > 0) ||
            _remaining == 0)
            Stop();
        return target;
    }

    public void Stop()
    {
        _remaining = 0;
        _lastImpulse = null;
        _direction = 0;
    }
}

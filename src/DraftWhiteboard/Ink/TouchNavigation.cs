using System;
using System.Windows;

namespace DraftWhiteboard.Ink;

/// <summary>直接用触点位移驱动画布。速度采样只用于松手后的惯性，不对拖动位置做平滑。</summary>
internal sealed class TouchNavigation
{
    private int? _first, _second;
    private Point _a, _b;
    private double _distance;
    private readonly (Point Point, int Time)[] _samples = new (Point, int)[16];
    private int _next, _count;

    public bool Active => _first.HasValue;

    public bool Begin(int id, Point point, int time)
    {
        if (!Active)
        {
            _first = id;
            _a = point;
            Record(point, time);
        }
        else if (!_second.HasValue && id != _first)
        {
            _second = id;
            _b = point;
            _distance = (_b - _a).Length;
            _count = 0;
        }
        else return false;
        return true;
    }

    public bool Move(int id, Point point, int time, out Point origin, out Vector translation, out double scale)
    {
        origin = point;
        translation = default;
        scale = 1;
        if (id != _first && id != _second) return false;

        Point old = id == _first ? _a : _b;
        if (point == old) return false;
        translation = point - old;
        if (id == _first) _a = point;
        else _b = point;

        if (!_second.HasValue)
        {
            Record(point, time);
            return true;
        }

        origin = _a + (_b - _a) / 2;
        translation /= 2;
        double distance = (_b - _a).Length;
        // 触点几乎重合时只平移，避免交叉时出现很大的缩放跳变。
        if (distance >= 24 && _distance >= 24) scale = distance / _distance;
        _distance = distance;
        return true;
    }

    public Vector End(int id, int time)
    {
        if (id != _first && id != _second) return default;
        if (_second.HasValue)
        {
            if (id == _first) { _first = _second; _a = _b; }
            _second = null;
            _count = 0;
            Record(_a, time);
            return default;
        }
        Vector velocity = ReleaseVelocity(time);
        Reset();
        return velocity;
    }

    public void Reset()
    {
        _first = _second = null;
        _count = 0;
    }

    private void Record(Point point, int time)
    {
        _samples[_next] = (point, time);
        _next = (_next + 1) % _samples.Length;
        if (_count < _samples.Length) _count++;
    }

    private Vector ReleaseVelocity(int time)
    {
        var last = _samples[(_next + _samples.Length - 1) % _samples.Length];
        if (unchecked((uint)(time - last.Time)) > 60) return default;
        Vector velocity = default;
        for (int i = 2; i <= _count; i++)
        {
            var sample = _samples[(_next + _samples.Length - i) % _samples.Length];
            uint dt = unchecked((uint)(time - sample.Time));
            if (dt > 90) break;
            if (dt >= 12) velocity = (last.Point - sample.Point) / dt;
        }
        double speed = velocity.Length;
        return speed > 4 ? velocity * (4 / speed) : velocity;
    }
}

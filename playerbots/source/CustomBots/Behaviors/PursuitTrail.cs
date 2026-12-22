using System;
using System.Collections.Generic;
using Server;

namespace Server.CustomBots
{
    // A moving goal for direct steering and pathfinding. Both see the same
    // delayed position, even when a path is recalculated around a blocker.
    internal sealed class PursuitTrail : IPoint3D
    {
        private readonly Queue<(DateTime time, Point3D location)> _samples = new(6);
        private Mobile _target;
        private DateTime _lastSeen;
        private TimeSpan _reaction;

        public Point3D Position { get; private set; }
        public DateTime RunningUntil { get; private set; }
        public int X => Position.X;
        public int Y => Position.Y;
        public int Z => Position.Z;

        public void Reset()
        {
            _target = null;
            _samples.Clear();
            RunningUntil = DateTime.MinValue;
        }

        public Point3D Observe(Point3D from, Mobile target, DateTime now)
        {
            if (target != _target || now - _lastSeen > TimeSpan.FromSeconds(1))
            {
                Reset();
                _target = target;
                Position = target.Location;
                _reaction = TimeSpan.FromMilliseconds(Utility.RandomMinMax(180, 340));
            }

            _lastSeen = now;
            _samples.Enqueue((now, target.Location));
            while (_samples.Count > 0 && now - _samples.Peek().time >= _reaction)
            {
                var next = _samples.Dequeue().location;
                // Compare from the same tile so our own retreat cannot
                // make a stationary opponent look like a runner.
                int change = Distance(from, next) - Distance(from, Position);
                if (change > 0) RunningUntil = now + TimeSpan.FromSeconds(1);
                else if (change < 0) RunningUntil = DateTime.MinValue;
                Position = next;
            }
            return Position;
        }

        private static int Distance(Point3D a, Point3D b) =>
            Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }
}

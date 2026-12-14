using System;

namespace UpscaleBuddy.FrameGeneration;

public sealed class DynamicMultiplier
{
	private int target;
	private double last, work, elapsed;
	private int direction;

	public int Current { get; private set; } = 2;

	public static int Limit(int target, int minimum, int maximum, int supported) =>
		Math.Clamp(Math.Min(Math.Min(maximum, supported), target / Math.Clamp(minimum, 20, 120)), 2, 6);

	public void Reset()
	{
		this.Current = 2;
		this.target = this.direction = 0;
		this.elapsed = this.last = this.work = 0;
	}

	// Times are in seconds. Exclude the limiter and waits between our own presents.
	public int Update(int target, int limit, double now, double workSeconds)
	{
		double delta = now - this.last;
		if (this.target != target || delta <= 0 || delta > 0.25 || limit <= 2 || this.Current > limit)
		{
			this.Reset();
			this.target = target;
			this.last = now;
			this.work = Math.Min(workSeconds, 0.1);
			return this.Current;
		}

		this.last = now;
		this.work += (Math.Min(workSeconds, 0.1) - this.work) * (1 - Math.Exp(-delta / 0.35));

		// At 2x the game spends one display interval between presents. Count it once at every multiplier.
		double slots = 1 + this.work * target;
		int desired = Math.Clamp((int)Math.Ceiling(slots - 0.04), 2, limit);
		if (desired < this.Current)
			desired = Math.Min(this.Current, (int)Math.Ceiling(slots + 0.08));

		int change = Math.Sign(desired - this.Current);
		if (change == 0 || change != this.direction)
			this.elapsed = 0;
		this.direction = change;
		if (change != 0)
		{
			this.elapsed += delta;
			if (this.elapsed >= (change > 0 ? 2 : 5))
			{
				this.Current = desired;
				this.elapsed = 0;
			}
		}

		return this.Current;
	}

	// Leave room for the next game tick before the next batch is due.
	public static long Spacing(long period, int multiplier, long work) =>
		Math.Clamp((period - work) / (multiplier - 1), 0, period / multiplier);
}

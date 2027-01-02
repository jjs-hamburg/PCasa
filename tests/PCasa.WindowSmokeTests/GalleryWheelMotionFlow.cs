using PCasa.App.Services;

internal static class GalleryWheelMotionFlow
{
    internal static void Run()
    {
        static void Check(bool condition,string message)
        {
            if (!condition) throw new Exception(message);
        }
        static double Finish(GalleryWheelMotion motion,double offset,double extent=10000)
        {
            for (int i=0;i<100 && motion.IsMoving;i++)
                offset=motion.Advance(offset,extent,0.016);
            Check(!motion.IsMoving,"Wheel did not come to rest.");
            return offset;
        }
        var wheel = new GalleryWheelMotion();
        wheel.AddImpulse(-120,0);
        var first = wheel.Advance(0,10000,0.016);
        var second = wheel.Advance(first,10000,0.016);
        Check(first>0 && first<96 && second>first && second-first<first,
            "Wheel did not respond immediately and ease out.");
        Check(Math.Abs(Finish(wheel,second)-96)<0.001,"Slow notch changed its distance.");
        wheel.AddImpulse(-30,1);
        Check(Math.Abs(Finish(wheel,0)-24)<0.001,"Fractional wheel deltas lost precision.");

        double Rapid()
        {
            double offset=0;
            for(int i=0;i<4;i++)
            {
                wheel.AddImpulse(-120,2+i*0.04);
                offset=wheel.Advance(offset,10000,0.04);
            }
            return Finish(wheel,offset);
        }
        Check(Rapid()>4*96,"Quick wheel turns did not accelerate.");
        wheel.AddImpulse(-120,3);
        wheel.AddImpulse(-120,3.04);
        var forward=wheel.Advance(1000,10000,0.016);
        wheel.AddImpulse(120,3.05);
        var reverse=wheel.Advance(forward,10000,0.016);
        Check(reverse<forward && Math.Abs(Finish(wheel,reverse)-(forward-96))<0.001,
            "Reversal kept old momentum or old acceleration.");

        wheel.AddImpulse(120,4);
        Check(wheel.Advance(2,10000,0.016)==0 && !wheel.IsMoving,
            "Upper edge has residual motion.");
        wheel.AddImpulse(-120,5);
        Check(wheel.Advance(9998,10000,0.016)==10000 && !wheel.IsMoving,
            "Lower edge has residual motion.");
        wheel.AddImpulse(-120,6);
        for(int i=0;i<100;i++)wheel.AddImpulse(-120,6+i*0.001);
        Check(Finish(wheel,0)<=1200.001,"Repeated input left an unbounded scroll tail.");
        wheel.AddImpulse(-120,7);
        Check(wheel.Advance(0,10000,10)<96,"Stalled UI caught up with a giant jump.");
        wheel.Stop();
        Check(wheel.Advance(500,10000,0.016)==500 && !wheel.IsMoving,
            "Explicit navigation could not cancel the old tail.");
        Console.WriteLine("PASS: Dynamic wheel cadence, precision, ease-out, reversal, edge bounds and cancellation.");
    }
}

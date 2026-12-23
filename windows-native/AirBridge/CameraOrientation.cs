using System.Runtime.InteropServices;
namespace AirBridge;

internal static class CameraOrientation
{
    // Clockwise sensor transform, followed by horizontal mirror in display space.
    public static byte[] Apply(byte[] source, ref int width, ref int height, int degrees, bool mirror)
    {
        if(degrees==0 && !mirror) return source;
        int w=width,h=height;
        if(degrees is 90 or 270) (width,height)=(h,w);
        var output=new byte[source.Length];
        var inp=MemoryMarshal.Cast<byte,uint>(source.AsSpan());
        var dst=MemoryMarshal.Cast<byte,uint>(output.AsSpan());
        for(int y=0;y<h;y++)for(int x=0;x<w;x++){
            (int dx,int dy)=degrees switch {90=>(h-1-y,x),180=>(w-1-x,h-1-y),270=>(y,w-1-x),_=>(x,y)};
            if(mirror) dx=width-1-dx;
            dst[dy*width+dx]=inp[y*w+x];
        }
        return output;
    }
}

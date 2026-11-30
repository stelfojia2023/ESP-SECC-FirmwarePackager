using System;
using System.Text;

internal static class TestSupport
{
    internal static byte[] WithM4Header(byte[] data)
    {
        if (data.Length < 512) Array.Resize(ref data, 512);
        Encoding.ASCII.GetBytes("$-APPLICATION-$").CopyTo(data, 0);
        Array.Clear(data, 0x10, 20);
        Encoding.ASCII.GetBytes("fixture-M4").CopyTo(data, 0x10);
        Encoding.ASCII.GetBytes("$-END-$").CopyTo(data, 0x60);
        return data;
    }
}

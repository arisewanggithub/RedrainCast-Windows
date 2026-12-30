using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

public static class Av1Stream
{
    private static T Validate<T>(Func<T> validate)
    {
        try { return validate(); }
        catch (Av1BitstreamException error) { throw new ProtocolException(error.Message, error.Code); }
    }

    public static byte[] Configuration(byte[] data) => Validate(() => Av1Bitstream.Configuration(data));
    public static void ValidateConfiguration(byte[] data, int width, int height) =>
        Validate(() => { Av1Bitstream.ValidateConfiguration(data, width, height); return true; });
    public static (int Width, int Height) Dimensions(byte[] data) => Validate(() => Av1Bitstream.Dimensions(data));
    public static bool ValidateFrame(byte[] data, byte[] configuration) =>
        Validate(() => Av1Bitstream.ValidateFrame(data, configuration));
}

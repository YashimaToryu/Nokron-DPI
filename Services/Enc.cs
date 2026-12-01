using System.Text;

namespace Nokron.Services;

/// <summary>OEM-кодировка консоли (cp866) для чтения вывода netsh/sc.exe без «кракозябр».</summary>
public static class Enc
{
    public static Encoding Oem { get; } = Create();

    private static Encoding Create()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(866);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }
}

using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using AvaloniaRichEditor.Controls;

namespace BrainPending;

// Windows' own spell checker (the one Edge and Word use), with the user's languages and dictionary.
internal sealed class WindowsSpelling : IRichEditorSpelling
{
    // The checker is free-threaded COM. Made on the UI thread it would be a proxy, and every call
    // would pump window messages mid-paint, so it is made on a background thread instead and
    // the editor checks from there. Null when Windows has no checker for our language.
    private readonly Task<ISpellChecker?> _checker = Task.Run(CreateChecker);

    private WindowsSpelling() { }

    public static WindowsSpelling? Create() => OperatingSystem.IsWindows() ? new WindowsSpelling() : null;

    private ISpellChecker? Checker => _checker.GetAwaiter().GetResult();

    private static ISpellChecker? CreateChecker()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC"));
            if (type == null || Activator.CreateInstance(type) is not ISpellCheckerFactory factory) return null;
            foreach (var tag in new[] { CultureInfo.CurrentUICulture.Name, "en-US" })
            {
                if (tag.Length == 0) continue;
                factory.IsSupported(tag, out int supported);
                if (supported != 0) return factory.CreateSpellChecker(tag);
            }
        }
        catch (COMException) { }
        return null;
    }

    public IReadOnlyList<(int Start, int Length)> Check(string text)
    {
        var errors = new List<(int, int)>();
        if (Checker is not { } checker) return errors;
        try
        {
            var found = checker.Check(text);
            while (found.Next(out var error) == 0 && error != null)
            {
                // 1 = get suggestions, 2 = replace. 0 is none and 3 is a repeated word, which we leave alone.
                var action = error.CorrectiveAction;
                if (action is 1 or 2) errors.Add(((int)error.StartIndex, (int)error.Length));
            }
        }
        catch (COMException) { }
        return errors;
    }

    public IReadOnlyList<string> Suggest(string word)
    {
        var words = new List<string>();
        if (Checker is not { } checker) return words;
        try
        {
            var found = checker.Suggest(word);
            var one = new string[1];
            while (found.Next(1, one, IntPtr.Zero) == 0) words.Add(one[0]);
        }
        catch (COMException) { }
        return words;
    }

    public void Add(string word)
    {
        try { Checker?.Add(word); } catch (COMException) { }
    }

    public void Ignore(string word)
    {
        try { Checker?.Ignore(word); } catch (COMException) { }
    }

    // From spellcheck.h. Only the leading methods we call are declared; order must match the vtable.
    [ComImport, Guid("8E018A9D-2415-4677-BF08-794EA61F94BB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellCheckerFactory
    {
        IEnumString SupportedLanguages { get; }
        void IsSupported([MarshalAs(UnmanagedType.LPWStr)] string languageTag, out int value);
        ISpellChecker CreateSpellChecker([MarshalAs(UnmanagedType.LPWStr)] string languageTag);
    }

    [ComImport, Guid("B6FD0B71-E2BC-4653-8D05-F197E412770B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellChecker
    {
        string LanguageTag { [return: MarshalAs(UnmanagedType.LPWStr)] get; }
        IEnumSpellingError Check([MarshalAs(UnmanagedType.LPWStr)] string text);
        IEnumString Suggest([MarshalAs(UnmanagedType.LPWStr)] string word);
        void Add([MarshalAs(UnmanagedType.LPWStr)] string word);
        void Ignore([MarshalAs(UnmanagedType.LPWStr)] string word);
    }

    [ComImport, Guid("803E3BD4-2828-4410-8290-418D1D73C762"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumSpellingError
    {
        // S_OK while there are more, S_FALSE at the end.
        [PreserveSig] int Next(out ISpellingError? value);
    }

    [ComImport, Guid("B7C82D61-FBE8-4B47-9B27-6C0D2E0DE0A3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellingError
    {
        uint StartIndex { get; }
        uint Length { get; }
        int CorrectiveAction { get; }
        string Replacement { [return: MarshalAs(UnmanagedType.LPWStr)] get; }
    }
}

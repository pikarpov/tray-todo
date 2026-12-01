using System;
using System.Runtime.InteropServices;

namespace TrayTodo;

/// <summary>
/// Adds words to the Windows user dictionary through the Windows Spell Checking API
/// (ISpellChecker::Add). Words are stored per language under
/// %APPDATA%\Microsoft\Spelling\&lt;lang&gt;\default.dic and are shared with every app that uses
/// the Windows spell checker, including this one.
/// </summary>
static class WindowsDictionary
{
    public static bool Add(string word, string languageTag)
    {
        if (string.IsNullOrWhiteSpace(word)) return false;
        try
        {
            var factory = (ISpellCheckerFactory)new SpellCheckerFactoryClass();
            if (factory.IsSupported(languageTag, out var supported) != 0 || supported == 0) return false;
            if (factory.CreateSpellChecker(languageTag, out var checker) != 0 || checker == null) return false;
            return checker.Add(word.Trim()) == 0;
        }
        catch (COMException) { return false; }
        catch (InvalidCastException) { return false; }
    }

    [ComImport, Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC")]
    class SpellCheckerFactoryClass { }

    [ComImport, Guid("8E018A9D-2415-4677-BF08-794EA61F94BB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISpellCheckerFactory
    {
        [PreserveSig] int get_SupportedLanguages(out IntPtr value);
        [PreserveSig] int IsSupported([MarshalAs(UnmanagedType.LPWStr)] string languageTag, out int value);
        [PreserveSig] int CreateSpellChecker([MarshalAs(UnmanagedType.LPWStr)] string languageTag, out ISpellChecker value);
    }

    // Only the vtable slots up to Add are declared; the first three are placeholders, never called.
    [ComImport, Guid("B6FD0B71-E2BC-4653-8D05-F197E412770B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISpellChecker
    {
        [PreserveSig] int get_LanguageTag(out IntPtr value);
        [PreserveSig] int Check(IntPtr text, out IntPtr value);
        [PreserveSig] int Suggest(IntPtr word, out IntPtr value);
        [PreserveSig] int Add([MarshalAs(UnmanagedType.LPWStr)] string word);
    }
}

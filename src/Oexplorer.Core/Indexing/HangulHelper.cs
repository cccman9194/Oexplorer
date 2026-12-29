using System.Runtime.CompilerServices;

namespace Oexplorer.Core.Indexing;

/// <summary>
/// 고속 한글 초성(Chosung) 테이블 및 Zero-Allocation Span 기반 매칭 유틸리티.
/// </summary>
public static class HangulHelper
{
    // 유니코드 한글 음절 (U+AC00 ~ U+D7A3)의 19개 초성 (호환 자모 U+3131~U+314E)
    private static readonly char[] ChoList =
    [
        'ㄱ', 'ㄲ', 'ㄴ', 'ㄷ', 'ㄸ', 'ㄹ', 'ㅁ', 'ㅂ', 'ㅃ',
        'ㅅ', 'ㅆ', 'ㅇ', 'ㅈ', 'ㅉ', 'ㅊ', 'ㅋ', 'ㅌ', 'ㅍ', 'ㅎ'
    ];

    // 11,172개 한글 완성형 음절에 대한 O(1) 초성 룩업 테이블
    private static readonly char[] ChoTable = BuildChoTable();

    private static char[] BuildChoTable()
    {
        var table = new char[11172];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = ChoList[i / 588];
        }
        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static char ToChosungOrLower(char c)
    {
        if (c >= '\uAC00' && c <= '\uD7A3')
            return ChoTable[c - '\uAC00'];
        if (c >= 'A' && c <= 'Z')
            return (char)(c | 0x20);
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static char FastToLower(char c)
    {
        if (c <= 'Z')
            return c >= 'A' ? (char)(c | 0x20) : c;
        return c < 128 ? c : char.ToLowerInvariant(c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsChosungChar(char c)
    {
        return c is 'ㄱ' or 'ㄲ' or 'ㄴ' or 'ㄷ' or 'ㄸ' or 'ㄹ' or 'ㅁ' or 'ㅂ' or 'ㅃ'
            or 'ㅅ' or 'ㅆ' or 'ㅇ' or 'ㅈ' or 'ㅉ' or 'ㅊ' or 'ㅋ' or 'ㅌ' or 'ㅍ' or 'ㅎ';
    }

    /// <summary>
    /// 검색어에 한글 초성 호환 자모가 포함되어 있는지 검사 (예: "ㅂㄱㅅ", "2026ㅂㄱㅅ").
    /// </summary>
    public static bool HasChosungQuery(ReadOnlySpan<char> term)
    {
        for (int i = 0; i < term.Length; i++)
        {
            if (IsChosungChar(term[i]))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 문자열을 소문자로 변환하여 대상 버퍼에 채움 (Zero-Allocation).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FillLower(ReadOnlySpan<char> src, Span<char> dst)
    {
        for (int i = 0; i < src.Length; i++)
            dst[i] = FastToLower(src[i]);
    }

    /// <summary>
    /// 문자열을 초성/소문자 형태로 변환하여 대상 버퍼에 채움 (Zero-Allocation).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FillChosung(ReadOnlySpan<char> src, Span<char> dst)
    {
        for (int i = 0; i < src.Length; i++)
            dst[i] = ToChosungOrLower(src[i]);
    }
}

using System.Security.Cryptography;
using System.Text;
using FinTeczka.Application.Security;

namespace FinTeczka.Application.Tests.Security;

/// <summary>Rdzeń szyfrowania danych użytkowników: AES-GCM z AAD, klucz z hasła i z kodu odzyskiwania, pakiet pól wiersza.</summary>
public sealed class UserCryptoTests
{
    private static readonly byte[] Pepper = RandomNumberGenerator.GetBytes(32);

    [Fact]
    public void Sealed_data_opens_only_with_the_same_key_and_aad_and_any_change_is_detected()
    {
        var key = RandomNumberGenerator.GetBytes(Aead.KeyBytes);
        var sealedData = Aead.Seal(key, "kwota 1 234,56 zł"u8, "wiersz 1"u8);

        Assert.True(Aead.TryOpen(key, sealedData, "wiersz 1"u8, out var plain));
        Assert.Equal("kwota 1 234,56 zł", Encoding.UTF8.GetString(plain));
        Assert.False(Aead.TryOpen(key, sealedData, "wiersz 2"u8, out _)); // przeniesiony do innego wiersza
        Assert.False(Aead.TryOpen(RandomNumberGenerator.GetBytes(Aead.KeyBytes), sealedData, "wiersz 1"u8, out _));
        sealedData[^1] ^= 1;
        Assert.False(Aead.TryOpen(key, sealedData, "wiersz 1"u8, out _));
        Assert.False(Aead.TryOpen(key, new byte[Aead.Overhead - 1], "wiersz 1"u8, out _));
        Assert.NotEqual(Aead.Seal(key, "x"u8, []), Aead.Seal(key, "x"u8, [])); // losowy nonce
    }

    [Fact]
    public void Password_key_depends_on_password_salt_and_pepper_and_ignores_unicode_composition()
    {
        var salt = RandomNumberGenerator.GetBytes(UserKeyDerivation.SaltBytes);
        var key = UserKeyDerivation.PasswordKey("zażółć gęślą jaźń", salt, 1_000, Pepper);

        Assert.Equal(key, UserKeyDerivation.PasswordKey("zażółć gęślą jaźń", salt, 1_000, Pepper));
        // To samo hasło wpisane z klawiatury, która składa litery z ogonkami z dwóch znaków (postać NFD).
        Assert.Equal(key, UserKeyDerivation.PasswordKey("zażółć gęślą jaźń".Normalize(NormalizationForm.FormD), salt, 1_000, Pepper));
        Assert.NotEqual(key, UserKeyDerivation.PasswordKey("zażółć gęślą jaźn", salt, 1_000, Pepper));
        Assert.NotEqual(key, UserKeyDerivation.PasswordKey("zażółć gęślą jaźń", RandomNumberGenerator.GetBytes(16), 1_000, Pepper));
        Assert.NotEqual(key, UserKeyDerivation.PasswordKey("zażółć gęślą jaźń", salt, 1_000, RandomNumberGenerator.GetBytes(32))); // inny pieprz
        Assert.NotEqual(key, UserKeyDerivation.PasswordKey("zażółć gęślą jaźń", salt, 1_001, Pepper));
        Assert.Equal(Aead.KeyBytes, key.Length);
    }

    [Fact]
    public void Recovery_code_is_easy_to_retype_and_normalizes_typical_mistakes()
    {
        var code = RecoveryCode.Generate();
        Assert.Equal(RecoveryCode.Length, code.Length);
        Assert.DoesNotContain(code, c => c is 'I' or 'L' or 'O' or 'U');
        Assert.NotEqual(code, RecoveryCode.Generate());

        var shown = RecoveryCode.Format(code);
        Assert.Equal(RecoveryCode.Groups, shown.Split('-').Length);
        Assert.Equal(code, RecoveryCode.Normalize(shown));
        Assert.Equal(code, RecoveryCode.Normalize(" " + shown.ToLowerInvariant().Replace('-', ' ') + "\n"));

        Assert.Equal("0123456789ABCDEFGHJKMNPQRSTVWXYZ", RecoveryCode.Normalize("o123 4567 89ab cdef ghjk mnpq rstv wxyz"));
        Assert.Equal("1111" + new string('0', 28), RecoveryCode.Normalize("ILil" + new string('O', 28)));
        Assert.Null(RecoveryCode.Normalize(code[..^1]));          // za krótki
        Assert.Null(RecoveryCode.Normalize(code[..^1] + "U"));    // niedozwolony znak
        Assert.Null(RecoveryCode.Normalize(null));

        var salt = RandomNumberGenerator.GetBytes(UserKeyDerivation.SaltBytes);
        Assert.Equal(UserKeyDerivation.RecoveryKey(code, salt), UserKeyDerivation.RecoveryKey(RecoveryCode.Normalize(shown)!, salt));
        Assert.NotEqual(UserKeyDerivation.RecoveryKey(code, salt), UserKeyDerivation.RecoveryKey(code, RandomNumberGenerator.GetBytes(16)));
    }

    [Fact]
    public void Sealed_value_carries_the_key_id_and_is_bound_to_its_row()
    {
        var keyId = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(Aead.KeyBytes);
        var value = SealedValue.Seal(keyId, key, """{"Amount":"-120.50"}"""u8, "BankTransaction|wiersz-1"u8);

        Assert.True(SealedValue.IsSealed(value));
        Assert.False(SealedValue.IsSealed("zwykły tekst"));
        Assert.True(SealedValue.TryGetKeyId(value, out var readId));
        Assert.Equal(keyId, readId);
        Assert.True(SealedValue.TryOpen(value, key, "BankTransaction|wiersz-1"u8, out var plain));
        Assert.Equal("""{"Amount":"-120.50"}""", Encoding.UTF8.GetString(plain));
        Assert.False(SealedValue.TryOpen(value, key, "BankTransaction|wiersz-2"u8, out _));

        // Podmieniony identyfikator klucza w nagłówku też jest wykrywany (nagłówek jest częścią AAD).
        var raw = Convert.FromBase64String(value[SealedValue.Prefix.Length..]);
        raw[0] ^= 1;
        Assert.False(SealedValue.TryOpen(SealedValue.Prefix + Convert.ToBase64String(raw), key, "BankTransaction|wiersz-1"u8, out _));
        Assert.False(SealedValue.TryOpen("s1.!!!", key, [], out _));
        Assert.False(SealedValue.TryGetKeyId("s1.AAAA", out _));
    }
}

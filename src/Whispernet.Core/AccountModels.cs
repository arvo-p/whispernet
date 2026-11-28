using System.Security.Cryptography;

namespace Whispernet.Core;

/// <summary>
/// Métadonnées publiques persistées d'un compte auteur Whispernet.
/// </summary>
public sealed record AccountProfile(
    AuthorId AuthorId,
    string Username,
    string PublicKeySpkiBase64,
    bool IsPasswordProtected,
    DateTimeOffset CreatedAtUtc,
    string? KdfSaltBase64 = null,
    int KdfIterations = 0);

/// <summary>
/// Session applicative déverrouillée contenant la clé de signature et la DEK du dossier.
/// L'appel à <see cref="Dispose"/> efface la clé symétrique de la mémoire et libère la clé ECDSA.
/// </summary>
public sealed class AccountSession : IDisposable
{
    private readonly ECDsa _signingKey;
    private readonly byte[]? _folderDek;
    private bool _disposed;

    public AccountSession(AccountProfile profile, string accountDirectory, ECDsa signingKey, byte[]? folderDek)
    {
        Profile = profile;
        AccountDirectory = accountDirectory;
        _signingKey = signingKey;
        _folderDek = folderDek;
    }

    public AccountProfile Profile { get; }
    public string AccountDirectory { get; }
    public bool IsFolderEncrypted => _folderDek is not null;

    public byte[] SignData(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _signingKey.SignData(data, HashAlgorithmName.SHA256);
    }

    public byte[] DerivePairSecret(ReadOnlySpan<byte> peerPublicKeySpki)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ECParameters selfParams = _signingKey.ExportParameters(includePrivateParameters: true);
        using var selfEcdh = ECDiffieHellman.Create(selfParams);
        using var peerEcdh = ECDiffieHellman.Create();
        peerEcdh.ImportSubjectPublicKeyInfo(peerPublicKeySpki, out _);

        byte[] rawSecret = selfEcdh.DeriveRawSecretAgreement(peerEcdh.PublicKey);
        try
        {
            byte[] pairSecret = new byte[AccountCrypto.KeySizeBytes];
            HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                rawSecret,
                pairSecret,
                ReadOnlySpan<byte>.Empty,
                "whispernet-pair-secret-v1"u8);
            return pairSecret;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawSecret);
        }
    }

    public ReadOnlySpan<byte> GetFolderDek()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _folderDek ?? throw new InvalidOperationException("This account does not use a folder encryption key.");
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _signingKey.Dispose();

        if (_folderDek is not null)
            CryptographicOperations.ZeroMemory(_folderDek);
    }
}

/// <summary>
/// Service de création, déverrouillage, signature et stockage chiffré des comptes locaux.
/// </summary>
public interface IAccountService
{
    Task<AccountProfile> CreateAccountAsync(
        string username,
        string? password = null,
        CancellationToken cancellationToken = default);

    Task<AccountSession> UnlockAccountAsync(
        AuthorId authorId,
        string? password = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountProfile>> ListAccountsAsync(CancellationToken cancellationToken = default);

    Task WriteVaultFileAsync(
        AccountSession session,
        string relativePath,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken = default);

    Task<byte[]> ReadVaultFileAsync(
        AccountSession session,
        string relativePath,
        CancellationToken cancellationToken = default);

    byte[] SignData(AccountSession session, ReadOnlySpan<byte> data);

    bool VerifySignature(ReadOnlySpan<byte> publicKeySpki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature);

    byte[] DerivePairSecret(AccountSession session, ReadOnlySpan<byte> peerPublicKeySpki);
}

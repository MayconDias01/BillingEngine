using BillingEngine.Application.Interfaces;
using BillingEngine.Domain.Entities;
using BillingEngine.Domain.Exceptions;
using BillingEngine.Domain.Interfaces;
using MediatR;

namespace BillingEngine.Application.Commands.Auth.Register;

public class RegisterHandler : IRequestHandler<RegisterCommand, RegisterResult>
{
    private readonly IUserRepository _users;
    private readonly IPasswordHasher _hasher;
    private readonly ITotpService _totp;
    private readonly IEncryptionService _encryption;

    public RegisterHandler(
        IUserRepository users,
        IPasswordHasher hasher,
        ITotpService totp,
        IEncryptionService encryption)
    {
        _users = users;
        _hasher = hasher;
        _totp = totp;
        _encryption = encryption;
    }

    public async Task<RegisterResult> Handle(RegisterCommand request, CancellationToken ct)
    {
        // Normaliza o e-mail (lowercase + trim) para que a unicidade seja case-insensitive
        // e para que o login funcione independentemente de como o usuário digitou o e-mail.
        var email = request.Email.Trim().ToLowerInvariant();

        var existing = await _users.GetByEmailAsync(email, ct);
        if (existing is not null)
            // Mensagem genérica — evita user enumeration via /auth/register.
            // O motivo real (duplicate) fica apenas no log do servidor.
            throw new DomainException("Registration could not be completed.");

        var passwordHash = _hasher.Hash(request.Password);
        var totpSecret   = _totp.GenerateSecret();
        var qrUri        = _totp.GetQrUri(totpSecret, email);
        var encryptedSecret = _encryption.Encrypt(totpSecret);

        var user = User.Create(email, passwordHash, encryptedSecret);
        await _users.AddAsync(user, ct);

        return new RegisterResult(user.Id, totpSecret, qrUri);
    }
}

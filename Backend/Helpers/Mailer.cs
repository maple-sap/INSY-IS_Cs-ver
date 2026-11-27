// MailKit 5.0 turned SendAsync(MimeMessage) into an extension method in the MailKit namespace,
// so this using is required for client.SendAsync(message) to compile.
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace SuaveApi.Helpers;

public static class Mailer
{
    public static async Task SendAsync(string to, string subject, string body)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(Config.MailFrom));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        message.Body = new TextPart("plain") { Text = body };

        using var client = new SmtpClient();
        var socketOptions = Config.MailSecure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(Config.MailHost, Config.MailPort, socketOptions);
        await client.AuthenticateAsync(Config.MailUser, Config.MailPass);
        await client.SendAsync(message);
        await client.DisconnectAsync(true);
    }
}
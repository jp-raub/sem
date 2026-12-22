namespace Sem.Authentication.Mail;

// SMTPの暗号化方式（DBの有効設定の Security 列：0=StartTls・1=SslOnConnect）。環境変数 SEM_MAIL_* の設定型は廃止した（T31 段2）。
public enum MailSecurity { StartTls, SslOnConnect }

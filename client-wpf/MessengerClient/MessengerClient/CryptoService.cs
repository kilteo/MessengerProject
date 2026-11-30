using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MessengerClient
{
    public class EncryptedEnvelope
    {
        public string CipherText { get; set; }
        public string Iv { get; set; }
        public string KeyForReceiver { get; set; }
        public string KeyForSender { get; set; }
    }

    public static class CryptoService
    {
        // Генерация пары ключей RSA-2048 (возвращает чистый Base64 без переносов строк)
        public static (string PublicKeyXml, string PrivateKeyXml) GenerateRsaKeys()
        {
            using (RSA rsa = RSA.Create(2048))
            {
                string pubBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(rsa.ToXmlString(false)));
                string privBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(rsa.ToXmlString(true)));
                return (pubBase64, privBase64);
            }
        }

        // KEY WRAPPING: Шифрование приватного ключа мастер-паролем (AES-256 + PBKDF2)
        public static string WrapPrivateKey(string privateKeyXml, string masterPassword)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            using (var pbkdf2 = new Rfc2898DeriveBytes(masterPassword, salt, 100_000, HashAlgorithmName.SHA256))
            {
                byte[] derivedKey = pbkdf2.GetBytes(32); // 256 бит
                using (Aes aes = Aes.Create())
                {
                    aes.Key = derivedKey;
                    aes.GenerateIV();

                    using (var encryptor = aes.CreateEncryptor())
                    {
                        byte[] plainBytes = Encoding.UTF8.GetBytes(privateKeyXml);
                        byte[] cipherBytes = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);

                        // Упаковываем salt + iv + cipherBytes в Base64
                        return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(aes.IV)}:{Convert.ToBase64String(cipherBytes)}";
                    }
                }
            }
        }

        // KEY UNWRAPPING: Восстановление приватного ключа с помощью мастер-пароля на новом устройстве
        public static string UnwrapPrivateKey(string wrappedContainer, string masterPassword)
        {
            string[] parts = wrappedContainer.Split(':');
            byte[] salt = Convert.FromBase64String(parts[0]);
            byte[] iv = Convert.FromBase64String(parts[1]);
            byte[] cipherBytes = Convert.FromBase64String(parts[2]);

            using (var pbkdf2 = new Rfc2898DeriveBytes(masterPassword, salt, 100_000, HashAlgorithmName.SHA256))
            {
                byte[] derivedKey = pbkdf2.GetBytes(32);
                using (Aes aes = Aes.Create())
                {
                    aes.Key = derivedKey;
                    aes.IV = iv;

                    using (var decryptor = aes.CreateDecryptor())
                    {
                        byte[] plainBytes = decryptor.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
                        return Encoding.UTF8.GetString(plainBytes);
                    }
                }
            }
        }

        // ЦИФРОВОЙ КОНВЕРТ: Шифрование сообщения (одноразовый AES-256 + RSA-2048)
        public static string EncryptMessage(string plainText, string receiverPublicKeyXml, string senderPublicKeyXml)
        {
            using (Aes aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.GenerateKey();
                aes.GenerateIV();

                byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
                byte[] cipherBytes;

                using (var encryptor = aes.CreateEncryptor())
                {
                    cipherBytes = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
                }

                string encryptedKeyForReceiver = EncryptWithRsa(aes.Key, receiverPublicKeyXml);
                string encryptedKeyForSender = EncryptWithRsa(aes.Key, senderPublicKeyXml);

                var envelope = new EncryptedEnvelope
                {
                    CipherText = Convert.ToBase64String(cipherBytes),
                    Iv = Convert.ToBase64String(aes.IV),
                    KeyForReceiver = encryptedKeyForReceiver,
                    KeyForSender = encryptedKeyForSender
                };

                return JsonSerializer.Serialize(envelope);
            }
        }

        // РАСШИФРОВКА ЦИФРОВОГО КОНВЕРТА
        public static string DecryptMessage(string envelopeJson, string myPrivateKeyXml, bool isMine)
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<EncryptedEnvelope>(envelopeJson);
                if (envelope == null || string.IsNullOrEmpty(envelope.CipherText))
                    return envelopeJson; // На случай старых незашифрованных сообщений

                string targetEncryptedKey = isMine ? envelope.KeyForSender : envelope.KeyForReceiver;
                byte[] aesKey = DecryptWithRsa(targetEncryptedKey, myPrivateKeyXml);
                byte[] iv = Convert.FromBase64String(envelope.Iv);
                byte[] cipherBytes = Convert.FromBase64String(envelope.CipherText);

                using (Aes aes = Aes.Create())
                {
                    aes.Key = aesKey;
                    aes.IV = iv;
                    aes.Mode = CipherMode.CBC;

                    using (var decryptor = aes.CreateDecryptor())
                    {
                        byte[] plainBytes = decryptor.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
                        return Encoding.UTF8.GetString(plainBytes);
                    }
                }
            }
            catch
            {
                return "[Ошибка расшифровки сообщения]";
            }
        }

        private static string EncryptWithRsa(byte[] data, string publicKeyBase64)
        {
            using (RSA rsa = RSA.Create())
            {
                string xml = Encoding.UTF8.GetString(Convert.FromBase64String(publicKeyBase64));
                rsa.FromXmlString(xml);
                byte[] encrypted = rsa.Encrypt(data, RSAEncryptionPadding.OaepSHA256);
                return Convert.ToBase64String(encrypted);
            }
        }

        private static byte[] DecryptWithRsa(string base64Data, string privateKeyBase64)
        {
            using (RSA rsa = RSA.Create())
            {
                string xml = Encoding.UTF8.GetString(Convert.FromBase64String(privateKeyBase64));
                rsa.FromXmlString(xml);
                byte[] encryptedBytes = Convert.FromBase64String(base64Data);
                return rsa.Decrypt(encryptedBytes, RSAEncryptionPadding.OaepSHA256);
            }
        }
    }
}
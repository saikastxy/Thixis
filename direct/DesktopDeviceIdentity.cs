using System;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace LanDesktop.Direct
{
    // The key belongs to the current Windows user. Include the local Windows
    // installation in its name so a roaming profile does not reuse another PC's key.
    internal static class DesktopDeviceIdentity
    {
        private static readonly CngProvider Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
#if THIXIS_CHECKS
        internal static readonly string TestKeyName = "Thixis.Desktop.Test." + Guid.NewGuid().ToString("N");

        static DesktopDeviceIdentity()
        {
            AppDomain.CurrentDomain.ProcessExit += delegate {
                if (CngKey.Exists(TestKeyName, Provider))
                    using (CngKey key = CngKey.Open(TestKeyName, Provider)) key.Delete();
            };
        }
#endif

        private static string KeyName()
        {
#if THIXIS_CHECKS
            return TestKeyName;
#else
            Guid installation;
            if (!Guid.TryParse(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography",
                    "MachineGuid", null) as string, out installation) || installation == Guid.Empty)
                throw new InvalidOperationException("无法确认当前 Windows 安装，不能创建控制码设备身份。");
            return "Thixis.Desktop.v1." + installation.ToString("N");
#endif
        }

        private static CngKey OpenOrCreate(string name)
        {
            if (!CngKey.Exists(name, Provider))
            {
                var settings = new CngKeyCreationParameters {
                    Provider = Provider,
                    ExportPolicy = CngExportPolicies.None,
                    KeyUsage = CngKeyUsages.Signing | CngKeyUsages.Decryption
                };
                settings.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
                try { return CngKey.Create(CngAlgorithm.Rsa, name, settings); }
                catch (CryptographicException)
                {
                    // Another logon session may have created it. Never overwrite a key.
                    if (!CngKey.Exists(name, Provider)) throw;
                }
            }
            return CngKey.Open(name, Provider, CngKeyOpenOptions.Silent);
        }

        internal static X509Certificate2 CreateCertificate(bool reconnect = true)
        {
            try
            {
                using (CngKey key = OpenOrCreate(KeyName()))
                    return DesktopProtocol.CreateCertificate(key, reconnect);
            }
            catch (CryptographicException ex) { throw Unavailable(ex); }
            catch (UnauthorizedAccessException ex) { throw Unavailable(ex); }
            catch (SecurityException ex) { throw Unavailable(ex); }
        }

        private static InvalidOperationException Unavailable(Exception cause)
        {
            return new InvalidOperationException("无法使用当前 Windows 用户的设备密钥。请检查密钥存储权限，或改用一次性配对码。", cause);
        }
    }
}

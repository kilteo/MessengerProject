using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace MessengerClient
{
    public class MessageAlignmentConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool isMine && isMine)
                return HorizontalAlignment.Right;
            return HorizontalAlignment.Left;
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotImplementedException();
    }

    public class MessageBackgroundConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool isMine && isMine)
                return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9FDD3"));
            return Brushes.White;
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotImplementedException();
    }

    public partial class MainWindow : Window
    {
        private const string ServerIp = "127.0.0.1";
        private const int ServerPort = 10000;

        public int CurrentUserId;
        private string _myPublicKeyXml;
        private string _myPrivateKeyXml;

        // Постоянное TCP-соединение (Persistent Connection)
        private TcpClient _client;
        private StreamReader _reader;
        private StreamWriter _writer;
        private bool _isConnected = false;

        // Кэш публичных ключей собеседников: chat_id -> partnerPublicKeyXml
        private Dictionary<int, string> _partnerPublicKeys = new Dictionary<int, string>();
        // Очередь сообщений, ожидающих получения публичного ключа собеседника
        private Dictionary<int, Queue<string>> _pendingOutgoingMessages = new Dictionary<int, Queue<string>>();

        private ObservableCollection<MessageModel> _currentMessages = new ObservableCollection<MessageModel>();

        public MainWindow()
        {
            InitializeComponent();
            Chats.ItemsSource = new List<ChatModel>();
            MessagesList.ItemsSource = _currentMessages;
        }

        // Подключение к серверу и запуск фонового прослушивания Push-пакетов
        private async Task EnsureConnectedAsync()
        {
            if (_isConnected && _client != null && _client.Connected)
                return;

            _client = new TcpClient();
            await _client.ConnectAsync(ServerIp, ServerPort);
            NetworkStream stream = _client.GetStream();
            _reader = new StreamReader(stream, Encoding.UTF8);
            _writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };
            _isConnected = true;

            _ = Task.Run(ListenToServerAsync);
        }

        private async Task SendPacketAsync(string packet)
        {
            await EnsureConnectedAsync();
            await _writer.WriteLineAsync(packet);
        }

        // Постоянный цикл чтения входящих команд и Push-сообщений от сервера
        private async Task ListenToServerAsync()
        {
            try
            {
                while (_isConnected)
                {
                    string line = await _reader.ReadLineAsync();
                    if (line == null) break;

                    string[] parts = line.Split(new char[] { '|' }, 3);
                    string command = parts[0];

                    Dispatcher.Invoke(() => HandleServerCommand(command, parts));
                }
            }
            catch
            {
                _isConnected = false;
            }
        }

        private async void HandleServerCommand(string command, string[] parts)
        {
            if (command == "LOGIN_SUCCESS")
            {
                var doc = JsonDocument.Parse(parts[1]).RootElement;
                CurrentUserId = doc.GetProperty("user_id").GetInt32();
                _myPublicKeyXml = doc.GetProperty("public_key").GetString();
                string wrappedPrivateKey = doc.GetProperty("encrypted_private_key").GetString();

                // Пробуем загрузить локальный ключ или восстановить его из облачного контейнера (Key Wrapping)
                string keyPath = GetLocalKeyPath(CurrentUserId);
                if (File.Exists(keyPath))
                {
                    _myPrivateKeyXml = File.ReadAllText(keyPath);
                }
                else
                {
                    _myPrivateKeyXml = CryptoService.UnwrapPrivateKey(wrappedPrivateKey, PasswordBox.Password.Trim());
                    SaveLocalPrivateKey(CurrentUserId, _myPrivateKeyXml);
                }

                AuthScreen.Visibility = Visibility.Collapsed;
                ChatScreen.Visibility = Visibility.Visible;
                ErrorText.Text = "";
                await SendPacketAsync($"GET_CHATS|{CurrentUserId}");
            }
            else if (command == "LOGIN_ERROR")
            {
                ErrorText.Text = "Неверный логин или пароль!";
                PasswordBox.Clear();
            }
            else if (command == "REGISTER_SUCCESS")
            {
                CurrentUserId = int.Parse(parts[1]);
                SaveLocalPrivateKey(CurrentUserId, _myPrivateKeyXml);

                AuthScreen.Visibility = Visibility.Collapsed;
                ChatScreen.Visibility = Visibility.Visible;
                RegErrorText.Text = "";
                await SendPacketAsync($"GET_CHATS|{CurrentUserId}");
            }
            else if (command == "REGISTER_ERROR")
            {
                string reason = parts.Length > 1 ? parts[1] : "Неизвестная ошибка";
                RegErrorText.Text = "Ошибка: " + reason;
                MessageBox.Show("Ошибка регистрации: " + reason);
                RegPasswordBox.Clear();
                RegPasswordCheckBox.Clear();
            }
            else if (command == "GET_CHATS_SUCCESS")
            {
                int? selectedChatId = (Chats.SelectedItem as ChatModel)?.Id;
                var myChats = JsonSerializer.Deserialize<List<ChatModel>>(parts[1]);

                // Показываем в превью списка чатов статус шифрования
                foreach (var chat in myChats)
                {
                    if (!string.IsNullOrEmpty(chat.LastMessage) && chat.LastMessage.StartsWith("{"))
                        chat.LastMessage = "Зашифрованное сообщение";
                }

                Chats.ItemsSource = myChats;
                if (selectedChatId.HasValue)
                {
                    foreach (ChatModel item in Chats.Items)
                    {
                        if (item.Id == selectedChatId.Value)
                        {
                            Chats.SelectedItem = item;
                            break;
                        }
                    }
                }
            }
            else if (command == "PUBLIC_KEY_SUCCESS")
            {
                int chatId = int.Parse(parts[1]);
                var doc = JsonDocument.Parse(parts[2]).RootElement;
                string partnerKey = doc.GetProperty("public_key").GetString();
                _partnerPublicKeys[chatId] = partnerKey;

                // Если в очереди висели сообщения, ожидающие ключ собеседника — шифруем и отправляем
                if (_pendingOutgoingMessages.TryGetValue(chatId, out var queue))
                {
                    while (queue.Count > 0)
                    {
                        string plainText = queue.Dequeue();
                        await EncryptAndSendNowAsync(chatId, plainText, partnerKey);
                    }
                }
            }
            else if (command == "GET_MESSAGES_SUCCESS")
            {
                int chatId = int.Parse(parts[1]);
                var history = JsonSerializer.Deserialize<List<MessageModel>>(parts[2]);
                _currentMessages.Clear();

                for (int i = 0; i < history.Count; i++)
                {
                    var msg = history[i];
                    msg.IsMine = (msg.SenderId == CurrentUserId);
                    msg.Text = CryptoService.DecryptMessage(msg.Text, _myPrivateKeyXml, msg.IsMine);

                    bool isNewDay = (i == 0) || (msg.Time.Date != history[i - 1].Time.Date);
                    FormatDateBanner(msg, isNewDay);
                    _currentMessages.Add(msg);
                }

                if (_currentMessages.Count > 0)
                    MessagesList.ScrollIntoView(_currentMessages[_currentMessages.Count - 1]);
            }
            else if (command == "NEW_MESSAGE_PUSH")
            {
                // Мгновенное получение нового сообщения от сервера без таймера!
                var doc = JsonDocument.Parse(parts[1]).RootElement;
                int incomingChatId = doc.GetProperty("chat_id").GetInt32();

                if (Chats.SelectedItem is ChatModel selectedChat && selectedChat.Id == incomingChatId)
                {
                    var incomingMsg = new MessageModel
                    {
                        SenderId = doc.GetProperty("sender_id").GetInt32(),
                        SenderName = doc.GetProperty("sender_name").GetString(),
                        Text = doc.GetProperty("text").GetString(),
                        Time = doc.GetProperty("time").GetDateTime(),
                        IsMine = false
                    };

                    incomingMsg.Text = CryptoService.DecryptMessage(incomingMsg.Text, _myPrivateKeyXml, false);
                    bool isNewDay = (_currentMessages.Count == 0) ||
                                    (incomingMsg.Time.Date != _currentMessages[_currentMessages.Count - 1].Time.Date);
                    FormatDateBanner(incomingMsg, isNewDay);

                    _currentMessages.Add(incomingMsg);
                    MessagesList.ScrollIntoView(incomingMsg);
                }

                await SendPacketAsync($"GET_CHATS|{CurrentUserId}");
            }
            else if (command == "CREATE_CHAT_RESULT")
            {
                string[] resParts = parts[1].Split('|');
                if (resParts[0] == "SUCCESS" || resParts[0] == "CHAT_ALREADY_EXISTS")
                {
                    SearchUserBox.Text = "";
                    await SendPacketAsync($"GET_CHATS|{CurrentUserId}");
                }
                else if (resParts[0] == "USER_NOT_FOUND")
                    MessageBox.Show("Пользователь с таким логином не найден!");
                else if (resParts[0] == "CANNOT_CHAT_WITH_SELF")
                    MessageBox.Show("Нельзя создать чат с самим собой!");
            }
        }

        private void FormatDateBanner(MessageModel msg, bool isNewDay)
        {
            if (isNewDay)
            {
                msg.DateBannerVisibility = Visibility.Visible;
                if (msg.Time.Date == DateTime.Today)
                    msg.DateBannerText = "Сегодня";
                else if (msg.Time.Date == DateTime.Today.AddDays(-1))
                    msg.DateBannerText = "Вчера";
                else
                    msg.DateBannerText = msg.Time.Date.ToString("d MMMM");
            }
            else
            {
                msg.DateBannerVisibility = Visibility.Collapsed;
            }
        }

        private string GetLocalKeyPath(int userId)
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Keys");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, $"private_key_{userId}.xml");
        }

        private void SaveLocalPrivateKey(int userId, string privateKeyXml)
        {
            File.WriteAllText(GetLocalKeyPath(userId), privateKeyXml);
        }

        private async void LoginButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(LoginBox.Text) || string.IsNullOrWhiteSpace(PasswordBox.Password))
            {
                ErrorText.Text = "Введите данные во все поля!";
                return;
            }

            try
            {
                await SendPacketAsync($"LOGIN|{LoginBox.Text.Trim()}|{PasswordBox.Password.Trim()}");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка подключения: " + ex.Message);
            }
        }

        private async void RegistrationButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(RegLoginBox.Text) || string.IsNullOrWhiteSpace(RegNameBox.Text) ||
                string.IsNullOrWhiteSpace(RegPasswordBox.Password) || string.IsNullOrWhiteSpace(RegPasswordCheckBox.Password))
            {
                RegErrorText.Text = "Введите данные во все поля!";
                return;
            }

            if (RegPasswordBox.Password != RegPasswordCheckBox.Password)
            {
                RegErrorText.Text = "Пароли не совпадают!";
                return;
            }

            try
            {
                string password = RegPasswordBox.Password.Trim();
                // Генерируем пару RSA-2048 и упаковываем приватный ключ мастер-паролем (Key Wrapping)
                var keys = CryptoService.GenerateRsaKeys();
                _myPublicKeyXml = keys.PublicKeyXml;
                _myPrivateKeyXml = keys.PrivateKeyXml;
                string wrappedPrivateKey = CryptoService.WrapPrivateKey(_myPrivateKeyXml, password);

                string packet = $"REGISTER|{RegLoginBox.Text.Trim()}|{password}|{RegNameBox.Text.Trim()}|{_myPublicKeyXml}|{wrappedPrivateKey}";
                await SendPacketAsync(packet);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка подключения: " + ex.Message);
            }
        }

        private async void Chats_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Chats.SelectedItem is ChatModel selectedChat)
            {
                CurrentChatTittle.Visibility = Visibility.Visible;
                MessagesList.Visibility = Visibility.Visible;
                MessageInputPanel.Visibility = Visibility.Visible;
                CurrentChatTittle.Text = selectedChat.Title;

                // Запрашиваем историю и публичный ключ собеседника (если его еще нет в кэше)
                if (!_partnerPublicKeys.ContainsKey(selectedChat.Id))
                {
                    await SendPacketAsync($"GET_PUBLIC_KEY|{selectedChat.Id}|{CurrentUserId}");
                }
                await SendPacketAsync($"GET_MESSAGES|{selectedChat.Id}");
            }
        }

        private async void SendMessageToServer()
        {
            if (string.IsNullOrWhiteSpace(MessageInputBox.Text))
                return;

            if (Chats.SelectedItem is ChatModel selectedChat)
            {
                string plainText = MessageInputBox.Text.Trim();
                MessageInputBox.Text = "";

                if (_partnerPublicKeys.TryGetValue(selectedChat.Id, out string partnerPublicKey))
                {
                    await EncryptAndSendNowAsync(selectedChat.Id, plainText, partnerPublicKey);
                }
                else
                {
                    // Если публичный ключ еще не пришел с сервера — ставим в очередь и запрашиваем ключ
                    if (!_pendingOutgoingMessages.ContainsKey(selectedChat.Id))
                        _pendingOutgoingMessages[selectedChat.Id] = new Queue<string>();

                    _pendingOutgoingMessages[selectedChat.Id].Enqueue(plainText);
                    await SendPacketAsync($"GET_PUBLIC_KEY|{selectedChat.Id}|{CurrentUserId}");
                }
            }
        }

        private async Task EncryptAndSendNowAsync(int chatId, string plainText, string partnerPublicKey)
        {
            // Шифруем сообщение (Цифровой конверт: AES-256 + RSA-2048)
            string encryptedEnvelopeJson = CryptoService.EncryptMessage(plainText, partnerPublicKey, _myPublicKeyXml);
            await SendPacketAsync($"SEND_MESSAGE|{chatId}|{CurrentUserId}|{encryptedEnvelopeJson}");

            // Сразу отображаем свое сообщение в окне чата
            var myMsg = new MessageModel
            {
                SenderId = CurrentUserId,
                Text = plainText,
                Time = DateTime.Now,
                IsMine = true
            };
            bool isNewDay = (_currentMessages.Count == 0) ||
                            (myMsg.Time.Date != _currentMessages[_currentMessages.Count - 1].Time.Date);
            FormatDateBanner(myMsg, isNewDay);
            _currentMessages.Add(myMsg);
            MessagesList.ScrollIntoView(myMsg);

            await SendPacketAsync($"GET_CHATS|{CurrentUserId}");
        }

        private async void CreateChatButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(SearchUserBox.Text))
                return;

            try
            {
                await SendPacketAsync($"CREATE_CHAT|{CurrentUserId}|{SearchUserBox.Text.Trim()}");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка при создании чата: " + ex.Message);
            }
        }

        private void RegistrationButton_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            LoginPanel.Visibility = Visibility.Collapsed;
            RegisterPanel.Visibility = Visibility.Visible;
            LoginBox.Clear();
            PasswordBox.Clear();
        }

        private void RegLoginButton_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            LoginPanel.Visibility = Visibility.Visible;
            RegisterPanel.Visibility = Visibility.Collapsed;
            RegLoginBox.Clear();
            RegNameBox.Clear();
            RegPasswordBox.Clear();
            RegPasswordCheckBox.Clear();
        }

        private void MessageInputBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            PlaceholderText.Visibility = string.IsNullOrEmpty(MessageInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            SendCustomButton.Visibility = string.IsNullOrWhiteSpace(MessageInputBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SendCustomButton_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => SendMessageToServer();

        private void MessageInputBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
                SendMessageToServer();
        }

        private void Logout_Click(object sender, RoutedEventArgs e)
        {
            _isConnected = false;
            _client?.Close();
            _partnerPublicKeys.Clear();
            _currentMessages.Clear();

            CurrentUserId = 0;
            _myPrivateKeyXml = null;
            _myPublicKeyXml = null;
            Chats.ItemsSource = null;
            CurrentChatTittle.Text = "";

            CurrentChatTittle.Visibility = Visibility.Collapsed;
            MessagesList.Visibility = Visibility.Collapsed;
            MessageInputPanel.Visibility = Visibility.Collapsed;

            PasswordBox.Clear();
            LoginBox.Clear();

            ChatScreen.Visibility = Visibility.Collapsed;
            AuthScreen.Visibility = Visibility.Visible;
        }

        public class ChatModel
        {
            [JsonPropertyName("chat_id")]
            public int Id { get; set; }
            [JsonPropertyName("name")]
            public string Title { get; set; }
            [JsonPropertyName("last_message")]
            public string LastMessage { get; set; }
            [JsonPropertyName("sent_at")]
            public string Date { get; set; }
        }

        public class MessageModel
        {
            [JsonPropertyName("sender_id")]
            public int SenderId { get; set; }
            [JsonPropertyName("sender_name")]
            public string SenderName { get; set; }
            [JsonPropertyName("text")]
            public string Text { get; set; }
            [JsonPropertyName("time")]
            public DateTime Time { get; set; }
            public bool IsMine { get; set; }
            public string DateBannerText { get; set; }
            public Visibility DateBannerVisibility { get; set; } = Visibility.Collapsed;
        }
    }
}
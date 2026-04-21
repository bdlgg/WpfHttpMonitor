using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Text.Encodings.Web;

namespace WpfHttpMonitor
{
    
    public partial class MainWindow : Window
    {
        private HttpListener _listener;
        private CancellationTokenSource _serverCts;
        private readonly HttpClient _client = new HttpClient();

        private readonly ObservableCollection<LogItem> _filteredLogs = new ObservableCollection<LogItem>();
        private readonly List<LogItem> _alllogs = new List<LogItem>();
        private readonly List<StoredMessage> _messages = new List<StoredMessage>();
        private readonly Dictionary<string, int> _requestsPerMinute = new Dictionary<string, int>();

        private readonly object _lockObj = new object();
        private readonly DispatcherTimer _uiTimer = new DispatcherTimer();

        private DateTime _serverStartedAt;
        private int _totalRequests = 0;
        private int _getRequests = 0;
        private int _postRequests = 0;
        private long _totalProcessingMs = 0;
        private int _nextMessageId = 1;

        private string LogFilePath
        {
            get { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs.txt"); }
        }
        public MainWindow()
        {
            InitializeComponent();
            LogsDataGrid.ItemsSource = _filteredLogs;

            _uiTimer.Interval = TimeSpan.FromSeconds(1);
            _uiTimer.Tick += UiTimer_Tick;
            _uiTimer.Start();

            UpdateStats();
            DrawChart();
        }

        private void UiTimer_Tick(object sender, EventArgs e)
        {
            if (_serverStartedAt != default(DateTime) && _listener != null && _listener.IsListening)
                UptimeTextBlock.Text = (DateTime.Now - _serverStartedAt).ToString(@"hh\:mm\:ss");
            else
                UptimeTextBlock.Text = "00:00:00";
            DrawChart();
        }

        private async void StartServerButton_Click(object sender, EventArgs e)
        {
            if (_listener != null && _listener.IsListening)
            {
                MessageBox.Show("Сервер уже запущен");
                return;
            }
            int port;
            if (!int.TryParse(PortTextBox.Text, out port) || port < 1 || port > 65535)
            {
                MessageBox.Show("Введите корректный порт.");
                return;
            }
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add("http://localhost:" + port + "/");
                _listener.Start();

                _serverCts = new CancellationTokenSource();
                _serverStartedAt = DateTime.Now;

                StartServerButton.IsEnabled = false;
                StopServerButton.IsEnabled = true;
                ServerStatusTextBlock.Text = "Сервер запущен http://localhost:" + port + "/";
                ServerStatusTextBlock.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0F766E"));
                WriteTextLog("Сервер запущен http://localhost:" + port + "/");
                _ = Task.Run(() => ListenLoopAsync(_serverCts.Token));
            }
            catch (HttpListenerException ex)
            {
                MessageBox.Show("Ошибка запуска HttpListener: " + ex.Message + "\nПопробуй другой порт или запусти Visual Studio от имени администратора.");
                WriteTextLog("Ошибка запуска сервера: " + ex);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка: " + ex.Message);
                WriteTextLog("Ошибка запуска сервера: " + ex);
            }
        }

        private void StopServerButton_Click(object sender, RoutedEventArgs e)
        {
            StopServer();
        }

        private void StopServer()
        {
            try
            {
                if (_serverCts != null)
                    _serverCts.Cancel();
                if (_listener != null)
                {
                    if (_listener.IsListening)
                        _listener.Stop();
                    _listener.Close();
                    _listener = null;
                }
                StartServerButton.IsEnabled = true;
                StopServerButton.IsEnabled = false;
                ServerStatusTextBlock.Text = "Сервер остановлен";
                ServerStatusTextBlock.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6B7280"));
                WriteTextLog("Сервер остановлен");
            }
            catch (Exception ex)
            {
                WriteTextLog("Ошибка при остановке сервера: " + ex);
            }
        }

        private async Task ListenLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _listener != null && _listener.IsListening)
            {
                HttpListenerContext context = null;
                try
                {
                    context = await _listener.GetContextAsync();
                    _ = Task.Run(async () => ProccessRequestAsync(context), token);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() => WriteTextLog("Ошибка цикла сервера: " + ex.Message));
                }
            }   
        }

        private async Task ProccessRequestAsync (HttpListenerContext context)
        {
            var sw = Stopwatch.StartNew();

            string method = context.Request.HttpMethod;
            string url = context.Request.Url != null ? context.Request.Url.ToString() : "";
            string headers = GetHeadersText(context.Request.Headers);
            string body = "";
            int statusCode = 200;
            try
            {
                using (var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding))
                {
                    body = await reader.ReadToEndAsync();
                }

                if (method == "GET")
                {
                    var responseObj = new ServerStatusResponse
                    {
                        totalRequests = _totalRequests + 1,
                        getRequests = _getRequests + 1,
                        postRequests = _postRequests,
                        averageProcessingTimeMs = GetAverageProcessingTime(),
                        uptime = (_serverStartedAt == default(DateTime))
                            ? "00:00:00"
                            : (DateTime.Now - _serverStartedAt).ToString(@"hh\:mm\:ss"),
                        storedMessages = _messages.Count
                    };

                    await WriteJsonResponseAsync(context.Response, responseObj, 200);
                    statusCode = 200;
                }
                else if (method == "POST")
                {
                    if (string.IsNullOrWhiteSpace(body))
                    {
                        await WriteJsonResponseAsync(context.Response, new ErrorResponse
                        {
                            error = "Пустое тело запроса"
                        }, 400);

                        statusCode = 400;
                    }
                    else
                    {
                        MessageRequest requestObj = null;

                        try
                        {
                            requestObj = DeserializeJson<MessageRequest>(body);
                        }
                        catch
                        {
                            requestObj = null;
                        }

                        if (requestObj == null || string.IsNullOrWhiteSpace(requestObj.message))
                        {
                            await WriteJsonResponseAsync(context.Response, new ErrorResponse
                            {
                                error = "Некорректный JSON. Ожидается {\"message\":\"текст\"}"
                            }, 400);

                            statusCode = 400;
                        }
                        else
                        {
                            int id;

                            lock (_lockObj)
                            {
                                id = _nextMessageId++;
                                _messages.Add(new StoredMessage
                                {
                                    Id = id,
                                    Message = requestObj.message,
                                    CreatedAt = DateTime.Now
                                });
                            }

                            await WriteJsonResponseAsync(context.Response, new MessageResponse
                            {
                                id = id,
                                message = requestObj.message,
                                status = "saved"
                            }, 200);

                            statusCode = 200;
                        }
                    }
                }
                else
                {
                    await WriteJsonResponseAsync(context.Response, new ErrorResponse
                    {
                        error = "Метод не поддерживается"
                    }, 405);

                    statusCode = 405;
                }
            }
            catch (Exception ex)
            {
                statusCode = 500;

                try
                {
                    await WriteJsonResponseAsync(context.Response, new ErrorResponse
                    {
                        error = "Внутренняя ошибка сервера: " + ex.Message
                    }, 500);
                }
                catch
                {
                }
            }
            finally
            {
                sw.Stop();

                lock (_lockObj)
                {
                    _totalRequests++;

                    if (method == "GET")
                        _getRequests++;
                    else if (method == "POST")
                        _postRequests++;

                    _totalProcessingMs += sw.ElapsedMilliseconds;

                    string minuteKey = DateTime.Now.ToString("HH:mm");
                    if (_requestsPerMinute.ContainsKey(minuteKey))
                        _requestsPerMinute[minuteKey]++;
                    else
                        _requestsPerMinute[minuteKey] = 1;
                }

                var logItem = new LogItem
                {
                    Timestamp = DateTime.Now,
                    Direction = "IN",
                    Method = method,
                    Url = url,
                    Headers = headers,
                    Body = body,
                    StatusCode = statusCode,
                    DurationMs = sw.ElapsedMilliseconds
                };

                Dispatcher.Invoke(() =>
                {
                    AddLog(logItem);
                    UpdateStats();
                });

                try
                {
                    context.Response.OutputStream.Close();
                }
                catch
                {
                }
            }
        }
        private async Task WriteJsonResponseAsync(HttpListenerResponse response, object obj, int statusCode)
        {
            string json = SerializeJson(obj);
            byte[] buffer = Encoding.UTF8.GetBytes(json);

            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentEncoding = Encoding.UTF8;
            response.ContentLength64 = buffer.Length;

            await response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
        }
        private async void SendRequestButton_Click(object sender, RoutedEventArgs e)
        {
            string url = UrlTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(url))
            {
                MessageBox.Show("Введите URL.");
                return;
            }

            string method = GetSelectedComboText(MethodComboBox);
            string requestBody = RequestBodyTextBox.Text;

            var sw = Stopwatch.StartNew();

            try
            {
                WriteTextLog("Исходящий запрос: " + method + " " + url);

                HttpResponseMessage response;

                if (method == "GET")
                {
                    response = await _client.GetAsync(url);
                }
                else
                {
                    var content = new StringContent(requestBody, Encoding.UTF8, "application/json");
                    response = await _client.PostAsync(url, content);
                }

                int statusCode = (int)response.StatusCode;
                string responseText = await response.Content.ReadAsStringAsync();
                ResponseTextBox.Text = responseText;

                sw.Stop();

                AddLog(new LogItem
                {
                    Timestamp = DateTime.Now,
                    Direction = "OUT",
                    Method = method,
                    Url = url,
                    Headers = "Content-Type: application/json",
                    Body = requestBody,
                    StatusCode = statusCode,
                    DurationMs = sw.ElapsedMilliseconds
                });

                WriteTextLog("Ответ получен: " + statusCode);
            }
            catch (Exception ex)
            {
                sw.Stop();

                ResponseTextBox.Text = ex.ToString();
                WriteTextLog("Ошибка клиента: " + ex.Message);

                AddLog(new LogItem
                {
                    Timestamp = DateTime.Now,
                    Direction = "OUT",
                    Method = method,
                    Url = url,
                    Headers = "Content-Type: application/json",
                    Body = requestBody,
                    StatusCode = 500,
                    DurationMs = sw.ElapsedMilliseconds
                });
            }
        }
        private void AddLog(LogItem item)
        {
            lock (_lockObj)
            {
                _alllogs.Add(item);
            }

            WriteTextLog(
                item.TimeText + " | " +
                item.Direction + " | " +
                item.Method + " | " +
                item.Url + " | status=" + item.StatusCode +
                " | " + item.DurationMs + " ms" +
                (string.IsNullOrWhiteSpace(item.Body) ? "" : "\nBody: " + item.Body) +
                (string.IsNullOrWhiteSpace(item.Headers) ? "" : "\nHeaders: " + item.Headers) +
                "\n"
            );

            ApplyFilters();
        }

        private void WriteTextLog(string text)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + text;
            LogsTextBox.AppendText(line + Environment.NewLine);
            LogsTextBox.ScrollToEnd();

            try
            {
                File.AppendAllText(LogFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
            }
        }
        private void UpdateStats()
        {
            TotalRequestsTextBlock.Text = _totalRequests.ToString();
            GetRequestsTextBlock.Text = _getRequests.ToString();
            PostRequestsTextBlock.Text = _postRequests.ToString();
            AverageTimeTextBlock.Text = GetAverageProcessingTime().ToString("F2");
            StoredMessagesTextBlock.Text = _messages.Count.ToString();
        }
        private double GetAverageProcessingTime()
        {
            if (_totalRequests == 0)
                return 0;
            return (double)_totalProcessingMs / _totalRequests;
        }

        private string GetHeadersText(System.Collections.Specialized.NameValueCollection headers)
        {
            var sb = new StringBuilder();
            foreach (string key in headers.AllKeys)
            {
                sb.AppendLine(key + ": " + headers[key]);
            }
            return sb.ToString();
        }
        private void FilterChanged(object sender, EventArgs e)
        {
            ApplyFilters();
        }
        private void ApplyFilters()
        {
            string methodFilter = GetSelectedComboText(MethodFilterComboBox);
            string statusFilter = GetSelectedComboText(StatusFilterComboBox);
            List<LogItem> filtered;

            lock (_lockObj)
            {
                filtered = _alllogs.ToList();
            }
            if (methodFilter != "Все")
            {
                filtered = filtered.Where(x => x.Method == methodFilter).ToList();
            }

            if (statusFilter == "2xx")
            {
                filtered = filtered.Where(x => x.StatusCode >= 200 && x.StatusCode < 300).ToList();
            }
            else if (statusFilter == "4xx")
            {
                filtered = filtered.Where(x => x.StatusCode >= 400 && x.StatusCode < 500).ToList();
            }
            else if (statusFilter == "5xx")
            {
                filtered = filtered.Where(x => x.StatusCode >= 500 && x.StatusCode < 600).ToList();
            }
            _filteredLogs.Clear();
            foreach (var item in filtered.OrderByDescending(x => x.Timestamp))
            {
                _filteredLogs.Add(item);
            }
        }
        private string GetSelectedComboText(ComboBox comboBox)
        {
            if (comboBox == null)
                return "Все";

            var item = comboBox.SelectedItem as ComboBoxItem;
            return item != null ? item.Content.ToString() : "Все";
        }

        private void DrawChart()
        {
            if (ChartCanvas == null)
                return;
            ChartCanvas.Children.Clear();
            double width = ChartCanvas.ActualWidth;
            double height = ChartCanvas.ActualHeight;

            if (width <= 0 || height <= 0)
                return;
            Dictionary<string, int> data;
            lock (_lockObj)
            {
                var orderedData = _requestsPerMinute.OrderBy(x => x.Key).ToList();
                int skipCount = Math.Max(0, orderedData.Count - 10);
                data = orderedData.Skip(skipCount).ToDictionary(x => x.Key, x => x.Value);
            }
            if (data.Count == 0)
                return;
            int max = data.Values.Max();
            if (max == 0)
                max = 1;
             double leftPadding = 35;
            double bottomPadding = 25;
            double topPadding = 10;
            double usableWidth = width - leftPadding - 10;
            double usableHeight = height - bottomPadding - topPadding;
            double barWidth = usableWidth / data.Count;

            int index = 0;

            var yAxis = new Line
            {
                X1 = leftPadding,
                Y1 = topPadding,
                X2 = leftPadding,
                Y2 = topPadding + usableHeight,
                Stroke = Brushes.Black,
                StrokeThickness = 1
            };
            ChartCanvas.Children.Add(yAxis);

            var xAxis = new Line
            {
                X1 = leftPadding,
                Y1 = topPadding + usableHeight,
                X2 = leftPadding + usableWidth,
                Y2 = topPadding + usableHeight,
                Stroke = Brushes.Black,
                StrokeThickness = 1
            };
            ChartCanvas.Children.Add(xAxis);

            foreach (var pair in data)
            {
                double barHeight = usableHeight * pair.Value / max;
                double x = leftPadding + index * barWidth + 8;
                double y = topPadding + usableHeight - barHeight;

                var rect = new Rectangle
                {
                    Width = Math.Max(12, barWidth - 16),
                    Height = barHeight,
                    Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#14B8A6"))
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                ChartCanvas.Children.Add(rect);

                var valueText = new TextBlock
                {
                    Text = pair.Value.ToString(),
                    FontSize = 11,
                    Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0F766E"))
                };
                Canvas.SetLeft(valueText, x);
                Canvas.SetTop(valueText, y - 18);
                ChartCanvas.Children.Add(valueText);

                var label = new TextBlock
                {
                    Text = pair.Key,
                    FontSize = 10,
                    Foreground = Brushes.Black,
                    LayoutTransform = new RotateTransform(-25)
                };
                Canvas.SetLeft(label, x - 5);
                Canvas.SetTop(label, topPadding + usableHeight + 2);
                ChartCanvas.Children.Add(label);

                index++;
            }
        }
        private string SerializeJson(object obj)
        {
            var options = new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };

            return JsonSerializer.Serialize(obj, options);
        }

        private T DeserializeJson<T>(string json)
        {
            return JsonSerializer.Deserialize<T>(json);
        }

        protected override void OnClosed(EventArgs e)
        {
            StopServer();
            _client.Dispose();
            base.OnClosed(e);
        }
    }

    public class LogItem
    {
        public DateTime Timestamp { get; set; }
        public string Direction { get; set; }
        public string Method { get; set; }
        public string Url { get; set; }
        public string Headers { get; set; }
        public string Body { get; set; }
        public int StatusCode { get; set; }
        public long DurationMs { get; set; }

        public string TimeText
        {
            get { return Timestamp.ToString("yyyy-MM-dd HH:mm:ss"); }
        }
    }

    public class StoredMessage
    {
        public int Id { get; set; }
        public string Message { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public class MessageRequest
    {
        public string message { get; set; }
    }

    public class MessageResponse
    {
        public int id { get; set; }
        public string message { get; set; }
        public string status { get; set; }
    }

    public class ErrorResponse
    {
        public string error { get; set; }
    }

    public class ServerStatusResponse
    {
        public int totalRequests { get; set; }
        public int getRequests {  get; set; }
        public int postRequests { get; set; }
        public double averageProcessingTimeMs { get; set; }
        public string uptime { get; set; }
        public int storedMessages {  get; set; }
    }
}

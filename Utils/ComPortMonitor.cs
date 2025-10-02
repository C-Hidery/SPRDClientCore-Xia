using System;
using System.Collections.Generic;
using WmiLight;

public class ComPortMonitor : IDisposable
{
    private WmiConnection? _connection;
    private WmiEventSubscription? _subscription;
    public Action? OnSerialPortDisconnected;

    public ComPortMonitor(string port, Action? onSerialPortDisconnected = null)
    {
        OnSerialPortDisconnected = onSerialPortDisconnected;
        string wql = "SELECT * FROM Win32_DeviceChangeEvent WHERE EventType = 3";

        _connection = new WmiConnection(); 
        _subscription = _connection.CreateEventSubscription(wql, wmiObj =>
        {
            try
            {
                CheckPortStatus(port);
            }
            catch
            {
            }
        });
    }

    public void SetDisconnectedAction(Action action)
    {
        OnSerialPortDisconnected = action;
    }

    private void CheckPortStatus(string targetPort)
    {
        var availablePorts = GetAvailableCOMPorts();
        bool portExists = availablePorts.Exists(p => string.Equals(p, targetPort, StringComparison.OrdinalIgnoreCase));
        if (!portExists)
            OnSerialPortDisconnected?.Invoke();
    }

    public void Stop()
    {
        // 释放订阅与连接
        _subscription?.Dispose();
        _subscription = null;

        _connection?.Dispose();
        _connection = null;
    }

    public static List<string> GetAvailableCOMPorts()
    {
        var comPorts = new List<string>();
        using (var conn = new WmiConnection())
        {
            // 与你原来查询相同的 WQL
            foreach (var obj in conn.CreateQuery("SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%(COM%)%'"))
            {
                // 获取 Name 字段，例如 "USB-SERIAL CH340 (COM3)"
                string? name = obj.GetPropertyValue<string>("Name");
                if (!string.IsNullOrEmpty(name))
                {
                    int start = name.IndexOf("(COM", StringComparison.OrdinalIgnoreCase);
                    if (start >= 0)
                    {
                        int left = start + 1; // 原代码是 +1 保持一致
                        int end = name.IndexOf(')', left);
                        if (end > left)
                        {
                            string port = name.Substring(left, end - left);
                            comPorts.Add(port);
                        }
                    }
                }
            }
        }
        return comPorts;
    }

    public void Dispose()
    {
        Stop();
    }
}

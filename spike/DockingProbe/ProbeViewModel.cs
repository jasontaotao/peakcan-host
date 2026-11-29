using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DockingProbe;

/// <summary>
/// 模拟真实业务 ViewModel：移动视图时它的实例、计数器和内部对象身份都必须保持。
/// </summary>
public sealed class ProbeViewModel : INotifyPropertyChanged
{
    private int _counter;
    private string _note = "state-before-move";

    public string InstanceId { get; } = Guid.NewGuid().ToString("N");

    public int Counter
    {
        get => _counter;
        set
        {
            if (_counter == value)
            {
                return;
            }

            _counter = value;
            OnPropertyChanged();
        }
    }

    public string Note
    {
        get => _note;
        set
        {
            if (_note == value)
            {
                return;
            }

            _note = value;
            OnPropertyChanged();
        }
    }

    /// <summary>不可复制的身份标记，用来证明移动前后仍是同一个业务对象。</summary>
    public object Marker { get; } = new();

    public List<string> Frames { get; } = ["frame-1", "frame-2", "frame-3"];

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

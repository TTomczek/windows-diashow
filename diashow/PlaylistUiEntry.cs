using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace diashow;

public sealed class PlaylistUiEntry(PlaylistSummary playlist) : INotifyPropertyChanged
{
    private string _name = playlist.Name;
    private bool _isActive;
    private bool _isEditing;
    private bool _isMember;
    private string _deleteToolTip = string.Empty;
    private string _validationError = string.Empty;

    public Guid Id { get; } = playlist.Id;
    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }
    public bool IsActive
    {
        get => _isActive;
        set => SetField(ref _isActive, value);
    }

    public bool IsEditing
    {
        get => _isEditing;
        set => SetField(ref _isEditing, value);
    }

    public bool IsMember
    {
        get => _isMember;
        set => SetField(ref _isMember, value);
    }

    public string DeleteToolTip
    {
        get => _deleteToolTip;
        set => SetField(ref _deleteToolTip, value);
    }

    public string ValidationError
    {
        get => _validationError;
        set => SetField(ref _validationError, value);
    }

    public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        OnPropertyChanged(propertyName);
        if (propertyName == nameof(ValidationError))
            OnPropertyChanged(nameof(HasValidationError));
    }

    private void OnPropertyChanged(string? propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

namespace IPhoneMirror.App.Services;

internal sealed record TouchBatchRoute(string Target, Func<bool> IsCurrent, Func<int> NextPointerId,
    Func<IReadOnlyList<TouchPoint>, CancellationToken, Task> SendAsync,
    Func<double, double, (double X, double Y)> Transform);

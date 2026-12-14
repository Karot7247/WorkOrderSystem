namespace WorkOrderSystem.Services
{
    public class DashboardNotifierService
    {
        // 定義一個事件，讓看板可以訂閱
        public event Action? OnDashboardUpdated;

        // 當工單狀態改變時，呼叫這個方法來觸發廣播
        public void NotifyUpdate()
        {
            OnDashboardUpdated?.Invoke();
        }
    }
}
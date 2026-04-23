using ArcGIS.Core.CIM;
using ArcGIS.Core.Data;
using ArcGIS.Core.Geometry;
using ArcGIS.Desktop.Catalog;
using ArcGIS.Desktop.Core;
using ArcGIS.Desktop.Editing;
using ArcGIS.Desktop.Extensions;
using ArcGIS.Desktop.Framework;
using ArcGIS.Desktop.Framework.Contracts;
using ArcGIS.Desktop.Framework.Dialogs;
using ArcGIS.Desktop.Framework.Threading.Tasks;
using ArcGIS.Desktop.Layouts;
using ArcGIS.Desktop.Mapping;
using ArcGIS.Desktop.Mapping.Events;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace TestCut
{
    internal class CutViewModel : DockPane
    {
        private const string _dockPaneID = "TestCut_Cut";

        #region 初始化

        protected CutViewModel()
        {
            // 訂閱地圖切換事件 → 重新載入圖層清單
            ActiveMapViewChangedEvent.Subscribe(OnActiveMapViewChanged);
            // 訂閱地圖選取變更事件 → 更新已選取圖徵清單
            MapSelectionChangedEvent.Subscribe(OnMapSelectionChanged);

            // 初始載入
            _ = LoadLayersAsync();
        }

        ~CutViewModel()
        {
            // 解構時取消訂閱，避免記憶體洩漏
            ActiveMapViewChangedEvent.Unsubscribe(OnActiveMapViewChanged);
            MapSelectionChangedEvent.Unsubscribe(OnMapSelectionChanged);
        }

        internal static void Show()
        {
            DockPane pane = FrameworkApplication.DockPaneManager.Find(_dockPaneID);
            if (pane == null)
                return;
            pane.Activate();
        }

        #endregion

        #region 標題

        private string _heading = "裁切工具 (Split with Z)";
        public string Heading
        {
            get => _heading;
            set => SetProperty(ref _heading, value);
        }

        #endregion

        #region 圖層清單

        /// <summary>只列出含 Z 值的面圖層</summary>
        public ObservableCollection<FeatureLayer> AvailableLayers { get; }
            = new ObservableCollection<FeatureLayer>();

        private FeatureLayer _selectedLayer;
        public FeatureLayer SelectedLayer
        {
            get => _selectedLayer;
            set
            {
                SetProperty(ref _selectedLayer, value);
                // 切換圖層後重新整理已選取圖徵清單
                _ = RefreshSelectedFeaturesAsync();
                // 通知 Split 按鈕可用性
                NotifyPropertyChanged(nameof(CanActivateSplit));
            }
        }

        /// <summary>載入地圖中所有 PolygonZ 圖層</summary>
        private async Task LoadLayersAsync()
        {
            await QueuedTask.Run(() =>
            {
                var mapView = MapView.Active;
                if (mapView == null) return;

                var polygonZLayers = mapView.Map
                    .GetLayersAsFlattenedList()
                    .OfType<FeatureLayer>()
                    .Where(fl =>
                    {
                        try
                        {
                            var fClass = fl.GetFeatureClass();
                            if (fClass == null) return false;
                            var def = fClass.GetDefinition();
                            // 必須是面類型且有 Z 值
                            return def.GetShapeType() == GeometryType.Polygon
                                   && def.HasZ();
                        }
                        catch { return false; }
                    })
                    .ToList();

                // 回到 UI 執行緒更新集合
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    AvailableLayers.Clear();
                    foreach (var fl in polygonZLayers)
                        AvailableLayers.Add(fl);

                    // 預設優先選含「土地覆蓋型」的圖層，若無則選第一個
                    if (AvailableLayers.Count > 0 && _selectedLayer == null)
                    {
                        var preferred = AvailableLayers
                            .FirstOrDefault(l => l.Name.Contains("土地覆蓋型圖層"));
                        SelectedLayer = preferred ?? AvailableLayers[0];
                    }
                });
            });
        }

        /// <summary>手動重新整理圖層清單的 Command</summary>
        private ICommand _refreshLayersCommand;
        public ICommand RefreshLayersCommand =>
            _refreshLayersCommand ??= new RelayCommand(async () => await LoadLayersAsync());

        /// <summary>啟動 Pro 內建選取工具的 Command</summary>
        private ICommand _activateSelectToolCommand;
        public ICommand ActivateSelectToolCommand =>
            _activateSelectToolCommand ??= new RelayCommand(() =>
                FrameworkApplication.SetCurrentToolAsync("esri_mapping_selectByRectangleTool"));

        #endregion

        #region 已選取圖徵清單

        public ObservableCollection<FeatureItem> SelectedFeatureItems { get; }
            = new ObservableCollection<FeatureItem>();

        private FeatureItem _selectedFeatureItem;
        public FeatureItem SelectedFeatureItem
        {
            get => _selectedFeatureItem;
            set
            {
                SetProperty(ref _selectedFeatureItem, value);
                if (value != null)
                    _ = FlashFeatureOnMapAsync(value.Oid);
            }
        }

        private string _selectionStatus = "尚未選取圖徵";
        public string SelectionStatus
        {
            get => _selectionStatus;
            set => SetProperty(ref _selectionStatus, value);
        }

        /// <summary>更新 ListBox 中顯示的已選取圖徵資訊</summary>
        private async Task RefreshSelectedFeaturesAsync()
        {
            if (_selectedLayer == null)
            {
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    SelectedFeatureItems.Clear();
                    SelectionStatus = "尚未選取圖層";
                });
                return;
            }

            await QueuedTask.Run(() =>
            {
                var oids = _selectedLayer.GetSelection().GetObjectIDs().ToList();

                // 優先取 TypeName 欄位；若不存在則 fallback 到第一個可編輯字串欄位
                string displayField = null;
                try
                {
                    var def = _selectedLayer.GetFeatureClass().GetDefinition();
                    var fields = def.GetFields();

                    // 第一優先：TypeName
                    displayField = fields
                        .FirstOrDefault(f => f.Name.Equals("TypeName",
                            StringComparison.OrdinalIgnoreCase))?.Name;

                    // Fallback：第一個可編輯字串欄位
                    if (displayField == null)
                        displayField = fields
                            .FirstOrDefault(f => f.FieldType == FieldType.String
                                                 && f.IsEditable)?.Name;
                }
                catch { }

                var items = new List<FeatureItem>();

                if (oids.Count > 0 && displayField != null)
                {
                    try
                    {
                        using var cursor = _selectedLayer.Search(
                            new QueryFilter
                            {
                                ObjectIDs = oids.ToArray(),
                                SubFields = $"OBJECTID,{displayField}"
                            });
                        while (cursor.MoveNext())
                        {
                            using var row = cursor.Current;
                            var oid = row.GetObjectID();
                            var label = row[displayField]?.ToString() ?? "(空)";
                            items.Add(new FeatureItem(oid, $"OID: {oid}  |  {displayField}: {label}"));
                        }
                    }
                    catch
                    {
                        items.AddRange(oids.Select(o => new FeatureItem(o, $"OID: {o}")));
                    }
                }
                else
                {
                    items.AddRange(oids.Select(o => new FeatureItem(o, $"OID: {o}")));
                }

                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    SelectedFeatureItems.Clear();
                    foreach (var item in items)
                        SelectedFeatureItems.Add(item);

                    SelectionStatus = oids.Count > 0
                        ? $"已選取 {oids.Count} 個圖徵"
                        : "尚未選取圖徵（請在地圖上選取）";
                });
            });
        }

        /// <summary>在地圖上亮顯指定 OID 的圖徵</summary>
        private async Task FlashFeatureOnMapAsync(long oid)
        {
            var mapView = MapView.Active;
            if (mapView == null || _selectedLayer == null) return;

            await QueuedTask.Run(() =>
            {
                mapView.FlashFeature(_selectedLayer, oid);
            });
        }

        #endregion

        #region 事件處理

        private void OnActiveMapViewChanged(ActiveMapViewChangedEventArgs args)
        {
            _ = LoadLayersAsync();
        }

        private void OnMapSelectionChanged(MapSelectionChangedEventArgs args)
        {
            // 只有當變更的圖層包含目前選取的目標圖層才更新
            if (_selectedLayer == null) return;

            bool affected = args.Selection.ToDictionary().Keys
                .Any(lyr => lyr == _selectedLayer);

            if (affected)
                _ = RefreshSelectedFeaturesAsync();
        }

        #endregion

        #region Split 工具啟動

        public bool CanActivateSplit => _selectedLayer != null;

        private ICommand _activateSplitCommand;
        public ICommand ActivateSplitCommand =>
            _activateSplitCommand ??= new RelayCommand(OnActivateSplit, () => CanActivateSplit);

        private void OnActivateSplit()
        {
            if (_selectedLayer == null)
            {
                MessageBox.Show("請先選取目標圖層。", "Split 工具");
                return;
            }

            // 將目標圖層傳給 CutTool
            CutTool.TargetLayer = _selectedLayer;

            // 啟動 MapTool
            FrameworkApplication.SetCurrentToolAsync("TestCut_CutTool");
        }

        #endregion
    }

    /// <summary>
    /// 簡易 RelayCommand 實作
    /// </summary>
    internal class RelayCommand : ICommand
    {
        private readonly Action _execute;
        private readonly Func<bool> _canExecute;

        public RelayCommand(Action execute, Func<bool> canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
        }

        public event EventHandler CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }

        public bool CanExecute(object parameter) => _canExecute?.Invoke() ?? true;
        public void Execute(object parameter) => _execute();
    }

    /// <summary>
    /// 開啟 DockPane 的按鈕
    /// </summary>
    internal class Cut_ShowButton : Button
    {
        protected override void OnClick()
        {
            CutViewModel.Show();
        }
    }

    /// <summary>
    /// ListBox 顯示用的圖徵項目，持有 OID 供地圖亮顯使用
    /// </summary>
    internal class FeatureItem
    {
        public long Oid { get; }
        public string DisplayText { get; }

        public FeatureItem(long oid, string displayText)
        {
            Oid = oid;
            DisplayText = displayText;
        }

        public override string ToString() => DisplayText;
    }
}

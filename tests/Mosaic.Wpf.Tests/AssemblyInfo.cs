using Xunit.Sdk;
using Xunit.v3;

// 所有 WPF 测试类都加入 UiLocalizationCollection；该集合 DisableParallelization=true，
// 避免界面/语言全局状态在不同测试集合间并发。ParallelizationAttribute 保留为兜底。
[assembly: Parallelization(Mode = ParallelMode.None)]

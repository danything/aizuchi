// テストは互いに状態を共有しない (一時ディレクトリは Guid で分ける)。TUnit のときと同じく並列で走らせる
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
